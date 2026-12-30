using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LampaBox.App.Native;
using LampaBox.Core.Bridge;
using LampaBox.Core.Models;
using LampaBox.Core.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Brush = System.Windows.Media.Brush;

namespace LampaBox.App;

public partial class MainWindow : Window
{
    private readonly AppPaths _paths;
    private readonly ISettingsStore _settingsStore;
    private readonly TorrServerManager _torrServerManager;
    private readonly ITorrServerClient _torrServerClient;
    private readonly EndpointHealthChecker _healthChecker;
    private readonly GitHubReleaseInstaller _installer;
    private readonly AppUpdateService _updateService;
    private readonly LocalWebBridgeProxy _bridgeProxy;
    private readonly PlayerLauncher _playerLauncher;
    private readonly ILogger<MainWindow> _logger;
    private readonly DispatcherTimer _statsTimer;
    private readonly DispatcherTimer _playerHudHoverTimer;
    private readonly GamepadNavigator _gamepadNavigator;
    private bool _hudRevealArmed;

    private AppSettings _settings;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private bool _isFullscreen;
    private WindowState _previousWindowState = WindowState.Normal;
    private WindowStyle _previousWindowStyle = WindowStyle.SingleBorderWindow;
    private bool _allowClose;
    private string? _bridgeScriptId;
    private int _fullscreenHintVersion;
    private WindowState _stateBeforeTray = WindowState.Normal;

    private Process? _embeddedMpvProcess;
    private string? _embeddedMpvPipeName;
    private IReadOnlyList<PlaylistItem>? _embeddedPlaylist;
    private int _embeddedPlaylistIndex;
    private DateTime _embeddedMpvStartedUtc;
    private bool _embeddedMpvStoppedByUser;
    private bool _embeddedSafeRetryAttempted;
    private DetectedPlayer? _lastEmbeddedPlayer;
    private PlayMediaRequest? _lastEmbeddedRequest;
    private readonly Queue<string> _embeddedMpvStderrTail = new();
    private int _activeExternalPlayers;
    private bool _isPollingStats;
    private bool _isInstallingPlayer;
    private int _speedIndex;
    private static readonly double[] PlaybackSpeeds = [1.0, 1.25, 1.5, 2.0];
    private PlaybackProgressUpdate? _pendingPlaybackProgress;

    public MainWindow(
        AppPaths paths,
        ISettingsStore settingsStore,
        TorrServerManager torrServerManager,
        ITorrServerClient torrServerClient,
        EndpointHealthChecker healthChecker,
        GitHubReleaseInstaller installer,
        AppUpdateService updateService,
        LocalWebBridgeProxy bridgeProxy,
        PlayerLauncher playerLauncher,
        ILogger<MainWindow> logger)
    {
        InitializeComponent();

        _paths = paths;
        _settingsStore = settingsStore;
        _torrServerManager = torrServerManager;
        _torrServerClient = torrServerClient;
        _healthChecker = healthChecker;
        _installer = installer;
        _updateService = updateService;
        _bridgeProxy = bridgeProxy;
        _playerLauncher = playerLauncher;
        _logger = logger;

        _settings = _settingsStore.Load();
        WindowDwm.ApplyDarkTitleBar(this);
        VersionBadgeText.Text = $"v{AppUpdateService.GetCurrentAppVersion().ToString(3)}";

        _torrServerManager.StateChanged += TorrServerManager_StateChanged;
        _playerLauncher.ProgressUpdated += PlayerLauncher_ProgressUpdated;

        _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _statsTimer.Tick += StatsTimer_Tick;

        _playerHudHoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _playerHudHoverTimer.Tick += PlayerHudHoverTimer_Tick;

        _gamepadNavigator = new GamepadNavigator(this)
        {
            IsEnabled = _settings.EnableGamepadNavigation
        };

        Loaded += MainWindow_Loaded;
        StateChanged += MainWindow_StateChanged;
        Closing += MainWindow_Closing;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        SyncTopBarControls();
        InitializeTrayIcon();

        if (_settings.StartFullscreen)
        {
            SetFullscreen(true);
        }

        _statsTimer.Start();
        _gamepadNavigator.Start();
        await InitializeBackendAndWebViewAsync();
    }

    private async Task InitializeBackendAndWebViewAsync()
    {
        var torrTask = _settings.AutoStartTorrServer || _settings.TorrServerMode == TorrServerMode.RemoteUrl
            ? _torrServerManager.StartAsync(_settings)
            : Task.CompletedTask;

        if (!_settings.AutoStartTorrServer && _settings.TorrServerMode != TorrServerMode.RemoteUrl)
        {
            UpdateTorrServerIndicator(_torrServerManager.CurrentState);
        }

        var webViewTask = InitializeWebViewAsync();
        UpdateSetupBanner();
        _ = CheckAndStageAppUpdateAsync();

        if (_settings.AutoSwitchDeadMirror)
        {
            _ = CheckDeadMirrorInBackgroundAsync(webViewTask);
        }

        await Task.WhenAll(torrTask, webViewTask);
        UpdateSetupBanner();
    }

    private async Task CheckDeadMirrorInBackgroundAsync(Task webViewTask)
    {
        try
        {
            var mirrorCheck = await _healthChecker.ResolveWorkingLampaMirrorAsync(_settings.LampaUrl);
            if (!mirrorCheck.Switched)
            {
                return;
            }

            _settings.LampaUrl = mirrorCheck.SelectedUrl;
            await _settingsStore.SaveAsync(_settings);
            await webViewTask;

            await Dispatcher.InvokeAsync(() =>
            {
                SyncTopBarControls();
                NavigationErrorOverlay.Visibility = Visibility.Collapsed;
                LampaWebView.CoreWebView2?.Navigate(_settings.LampaUrl);
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Background Lampa mirror check skipped.");
        }
    }

    private async void StatsTimer_Tick(object? sender, EventArgs e)
    {
        if (_isPollingStats || !IsVisible || WindowState == WindowState.Minimized)
        {
            return;
        }

        var state = _torrServerManager.CurrentState;
        if (state.Status is not (TorrServerStatus.Running or TorrServerStatus.ExternalRunning))
        {
            ClearTorrServerCacheButton.Visibility = Visibility.Collapsed;
            _statsTimer.Interval = TimeSpan.FromSeconds(8);
            return;
        }

        _isPollingStats = true;
        try
        {
            ClearTorrServerCacheButton.Visibility = Visibility.Visible;
            var baseUrl = LocalWebBridgeProxy.GetEffectiveTorrServerBaseUrl(_settings);
            var stats = await _torrServerClient.GetStatsAsync(baseUrl);

            var nextText = stats.ActiveCount > 0 && stats.DownloadSpeedBytesPerSec > 0
                ? $"TorrServer • ↓ {stats.DownloadSpeedBytesPerSec / (1024.0 * 1024.0):F1} МБ/с • {stats.ActivePeers} пиров"
                : $"TorrServer: {state.Message}";

            if (!string.Equals(TorrServerStatusText.Text, nextText, StringComparison.Ordinal))
            {
                TorrServerStatusText.Text = nextText;
            }

            _statsTimer.Interval = stats.ActiveCount > 0
                ? TimeSpan.FromSeconds(3)
                : TimeSpan.FromSeconds(8);
        }
        finally
        {
            _isPollingStats = false;
        }
    }

    private async void ClearTorrServerCacheButton_Click(object sender, RoutedEventArgs e)
    {
        ClearTorrServerCacheButton.IsEnabled = false;
        try
        {
            var baseUrl = LocalWebBridgeProxy.GetEffectiveTorrServerBaseUrl(_settings);
            var removed = await _torrServerClient.ClearAllTorrentsAsync(baseUrl);
            TorrServerStatusText.Text = removed > 0
                ? $"TorrServer: очищено ({removed})"
                : "TorrServer: кэш пуст";
        }
        finally
        {
            ClearTorrServerCacheButton.IsEnabled = true;
        }
    }

    private async Task CheckAndStageAppUpdateAsync()
    {
        if (!_settings.AutoCheckUpdates)
        {
            return;
        }

        try
        {
            var update = await _updateService.CheckForUpdateAsync();
            if (update is null)
            {
                return;
            }

            await Dispatcher.InvokeAsync(() =>
            {
                UpdateBannerText.Text = $"Доступна новая версия LampaBox {update.TagName} — загрузка в фоне...";
                ApplyUpdateNowButton.Visibility = Visibility.Collapsed;
                UpdateBanner.Visibility = Visibility.Visible;
            });

            var stagedPath = await _updateService.DownloadUpdateAsync(update);

            await Dispatcher.InvokeAsync(() =>
            {
                if (System.Windows.Application.Current is App app)
                {
                    app.PendingUpdatePath = stagedPath;
                    app.PendingUpdateRelaunch = false;
                }

                UpdateBannerText.Text =
                    $"Обновление LampaBox {update.TagName} скачано (установится автоматически при закрытии или по кнопке справа).";
                ApplyUpdateNowButton.Visibility = Visibility.Visible;
                UpdateBanner.Visibility = Visibility.Visible;
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Background self-update download failed.");
            await Dispatcher.InvokeAsync(() => UpdateBanner.Visibility = Visibility.Collapsed);
        }
    }

    private void ApplyUpdateNowButton_Click(object sender, RoutedEventArgs e)
    {
        if (System.Windows.Application.Current is App app && !string.IsNullOrWhiteSpace(app.PendingUpdatePath))
        {
            app.PendingUpdateRelaunch = true;
        }
        ForceExit();
    }

    private void DismissUpdateBannerButton_Click(object sender, RoutedEventArgs e)
    {
        UpdateBanner.Visibility = Visibility.Collapsed;
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            _paths.EnsureDirectoriesExist();
            var envOptions = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments =
                    "--disk-cache-size=52428800 " +
                    "--disable-background-networking " +
                    "--disable-sync " +
                    "--disable-domain-reliability " +
                    "--disable-features=Translate,msWebOOUI,msPdfOOUI,OptimizationHints"
            };
            var env = await CoreWebView2Environment.CreateAsync(
                userDataFolder: _paths.WebView2ProfileDirectory,
                options: envOptions);

            await LampaWebView.EnsureCoreWebView2Async(env);

            var core = LampaWebView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = true;
            core.Settings.IsPinchZoomEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsSwipeNavigationEnabled = false;
            core.Settings.IsBuiltInErrorPageEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;

            core.AddWebResourceRequestedFilter($"{LocalWebBridgeProxy.TorrServerVirtualOrigin}/*", CoreWebView2WebResourceContext.All);
            core.AddWebResourceRequestedFilter($"{LocalWebBridgeProxy.ParserVirtualOrigin}/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += CoreWebView2_WebResourceRequested;
            core.WebMessageReceived += CoreWebView2_WebMessageReceived;
            core.NewWindowRequested += CoreWebView2_NewWindowRequested;
            core.ProcessFailed += CoreWebView2_ProcessFailed;
            core.NavigationStarting += (_, _) => Dispatcher.InvokeAsync(() => NavigationErrorOverlay.Visibility = Visibility.Collapsed);
            core.NavigationCompleted += CoreWebView2_NavigationCompleted;

            await InjectOrRefreshBridgeScriptAsync();

            core.Navigate(_settings.LampaUrl);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WebView2 initialization failed.");
            WebLoadingOverlay.Visibility = Visibility.Collapsed;
            WebViewErrorTitle.Text = "Не удалось инициализировать WebView2";
            WebViewErrorDetails.Text =
                $"Для отображения Lampa требуется Microsoft Edge WebView2 Runtime.\nТехническая ошибка: {ex.Message}";
            WebViewErrorOverlay.Visibility = Visibility.Visible;
        }
    }

    private void CoreWebView2_ProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        _logger.LogWarning("WebView2 process failed: {Kind}", e.ProcessFailedKind);
        Dispatcher.InvokeAsync(() =>
        {
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
            {
                WebViewErrorTitle.Text = "Движок браузера остановлен";
                WebViewErrorDetails.Text = "Попробуйте нажать «Перезагрузить» или перезапустите LampaBox.";
                WebViewErrorOverlay.Visibility = Visibility.Visible;
            }
            else
            {
                LampaWebView.CoreWebView2?.Reload();
            }
        });
    }

    private async Task InjectOrRefreshBridgeScriptAsync(bool forceApplyNow = false)
    {
        if (LampaWebView.CoreWebView2 is null)
        {
            return;
        }

        if (!string.IsNullOrEmpty(_bridgeScriptId))
        {
            LampaWebView.CoreWebView2.RemoveScriptToExecuteOnDocumentCreated(_bridgeScriptId);
            _bridgeScriptId = null;
        }

        var hasExternalPlayer = _settings.PlayerMode == PlayerMode.EmbeddedMpv ||
                                _playerLauncher.ResolvePlayer(_settings) is not null;
        var script = LampaBridgeScript.BuildInitializationScript(_settings, hasExternalPlayer);
        _bridgeScriptId = await LampaWebView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(script);

        var intercept = hasExternalPlayer && _settings.PlayerMode != PlayerMode.BuiltInWeb;
        await LampaWebView.CoreWebView2.ExecuteScriptAsync(
            $"if (window.__lampaBoxSetIntercept) window.__lampaBoxSetIntercept({(intercept ? "true" : "false")});");

        if (forceApplyNow)
        {
            await LampaWebView.CoreWebView2.ExecuteScriptAsync(
                "if (window.__lampaBoxApplyConfigNow) window.__lampaBoxApplyConfigNow();");
        }
    }

    private async void CoreWebView2_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp))
            {
                return;
            }

            if (typeProp.GetString() == "play")
            {
                var url = ReadJsonString(root, "url");
                var title = ReadJsonString(root, "title") ?? "LampaBox";
                double? startSeconds = root.TryGetProperty("startSeconds", out var startProp) && startProp.TryGetDouble(out var sec)
                    ? sec
                    : null;
                var timelineHash = ReadJsonString(root, "timelineHash");
                var playlistIndex = root.TryGetProperty("playlistIndex", out var idxProp) && idxProp.TryGetInt32(out var idx)
                    ? idx
                    : 0;

                List<PlaylistItem>? playlist = null;
                if (root.TryGetProperty("playlist", out var plProp) && plProp.ValueKind == JsonValueKind.Array)
                {
                    playlist = new List<PlaylistItem>();
                    foreach (var item in plProp.EnumerateArray())
                    {
                        var itemUrl = ReadJsonString(item, "url");
                        var itemTitle = ReadJsonString(item, "title") ?? "Серия";
                        if (!string.IsNullOrWhiteSpace(itemUrl))
                        {
                            playlist.Add(new PlaylistItem(
                                LocalWebBridgeProxy.RewriteVirtualStreamUrlForPlayer(itemUrl, _settings),
                                itemTitle));
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(url))
                {
                    var directUrl = LocalWebBridgeProxy.RewriteVirtualStreamUrlForPlayer(url, _settings);
                    _logger.LogInformation("Play requested in mode {Mode}: {Title} (playlist={Count})",
                        _settings.PlayerMode, title, playlist?.Count ?? 0);
                    var request = new PlayMediaRequest(
                        directUrl,
                        title,
                        startSeconds,
                        timelineHash,
                        playlist,
                        playlistIndex);

                    var launched = false;
                    if (_settings.PlayerMode == PlayerMode.EmbeddedMpv)
                    {
                        var embeddedMpv = _playerLauncher.ResolveEmbeddedMpv(_settings)
                                          ?? await EnsureEmbeddedMpvInstalledAsync();
                        if (embeddedMpv is not null)
                        {
                            launched = LaunchEmbeddedMpv(embeddedMpv, request);
                        }
                    }

                    if (!launched && _settings.PlayerMode != PlayerMode.EmbeddedMpv)
                    {
                        launched = await _playerLauncher.LaunchAsync(request, _settings);
                        if (launched)
                        {
                            _activeExternalPlayers++;
                            UpdateKeepAwakeState();
                            UpdateWebViewMemoryState();
                        }
                    }

                    if (!launched)
                    {
                        _logger.LogWarning("External/embedded player failed to launch; falling back to Lampa web player.");
                        await LampaWebView.CoreWebView2.ExecuteScriptAsync(
                            "if (window.__lampaBoxFallbackPlay) window.__lampaBoxFallbackPlay();");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to process WebView2 message.");
        }
    }

    private async Task<DetectedPlayer?> EnsureEmbeddedMpvInstalledAsync()
    {
        if (_isInstallingPlayer)
        {
            return null;
        }

        _isInstallingPlayer = true;
        PlayerInstallStatusText.Text = "Скачивание встроенного плеера LampaBox (выполняется один раз)...";
        PlayerInstallProgressBar.IsIndeterminate = true;
        PlayerInstallOverlay.Visibility = Visibility.Visible;

        var progress = new Progress<DownloadProgress>(p =>
        {
            PlayerInstallStatusText.Text = p.Stage;
            if (p.Percentage is { } pct)
            {
                PlayerInstallProgressBar.IsIndeterminate = false;
                PlayerInstallProgressBar.Value = pct;
            }
        });

        try
        {
            await _installer.InstallLatestMpvAsync(progress);
            _playerLauncher.InvalidateDiscoveryCache();
            UpdateSetupBanner();
            return _playerLauncher.ResolveEmbeddedMpv(_settings);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "On-demand embedded mpv install failed.");
            System.Windows.MessageBox.Show(
                $"Не удалось автоматически скачать встроенный плеер:\n{ex.Message}",
                "LampaBox",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return null;
        }
        finally
        {
            PlayerInstallOverlay.Visibility = Visibility.Collapsed;
            _isInstallingPlayer = false;
        }
    }

    private bool LaunchEmbeddedMpv(DetectedPlayer mpvPlayer, PlayMediaRequest request, bool safeFallbackMode = false)
    {
        if (!PlayerLauncher.TryValidateStreamUrl(request.Url, out var safeUri) || safeUri is null)
        {
            return false;
        }

        StopEmbeddedMpv();

        _lastEmbeddedPlayer = mpvPlayer;
        _lastEmbeddedRequest = request;
        _embeddedSafeRetryAttempted = safeFallbackMode;

        _speedIndex = 0;
        SpeedButton.Content = "1.0x";
        _embeddedPlaylist = request.Playlist;
        _embeddedPlaylistIndex = request.PlaylistIndex;
        EmbeddedPlayerTitle.Text = request.Title;
        EmbeddedPlayerTimeText.Text = "Буферизация...";
        SetEmbeddedPlayerBarVisible(true);
        NightAudioButton.Content = _settings.EnableNightAudioMode ? "Ночной ✓" : "Ночной";
        var hasPlaylist = request.Playlist is { Count: > 1 };
        EpisodesGroupBorder.Visibility = hasPlaylist ? Visibility.Visible : Visibility.Collapsed;
        EmbeddedPlayerOverlay.Visibility = Visibility.Visible;
        EmbeddedPlayerOverlay.UpdateLayout();

        var hwnd = MpvHost.HostHandle;
        if (hwnd == nint.Zero)
        {
            EmbeddedPlayerOverlay.Visibility = Visibility.Collapsed;
            return false;
        }

        var adjustedPlaylistIndex = 0;
        var playlistPath = safeFallbackMode
            ? null
            : _playerLauncher.WriteTempPlaylistFile(request, startFromSelectedIndex: false, out adjustedPlaylistIndex);
        var adjustedRequest = safeFallbackMode || playlistPath is null || adjustedPlaylistIndex == request.PlaylistIndex
            ? request
            : request with { PlaylistIndex = adjustedPlaylistIndex };
        var pipeName = $"lampabox-mpv-{Guid.NewGuid():N}";
        var startInfo = new ProcessStartInfo
        {
            FileName = mpvPlayer.ExecutablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        var buildArgs = PlayerLauncher.BuildPlayerArguments(
                     mpvPlayer,
                     adjustedRequest,
                     safeUri,
                     fullscreen: false,
                     ipcPipeName: pipeName,
                     playlistFilePath: playlistPath,
                     embedWindowHandle: hwnd,
                     safeFallbackMode: safeFallbackMode);
        foreach (var arg in buildArgs)
        {
            startInfo.ArgumentList.Add(arg);
        }
        if (!safeFallbackMode && _settings.EnableNightAudioMode)
        {
            startInfo.ArgumentList.Add("--af=lavfi=[dynaudnorm=f=150:g=15:p=0.9]");
        }

        lock (_embeddedMpvStderrTail)
        {
            _embeddedMpvStderrTail.Clear();
        }
        _embeddedMpvStoppedByUser = false;
        _embeddedMpvStartedUtc = DateTime.UtcNow;

        var proc = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };
        void AppendMpvLine(object? _, DataReceivedEventArgs line)
        {
            if (string.IsNullOrWhiteSpace(line.Data))
            {
                return;
            }
            lock (_embeddedMpvStderrTail)
            {
                if (_embeddedMpvStderrTail.Count >= 12)
                {
                    _embeddedMpvStderrTail.Dequeue();
                }
                _embeddedMpvStderrTail.Enqueue(line.Data);
            }
        }
        proc.OutputDataReceived += AppendMpvLine;
        proc.ErrorDataReceived += AppendMpvLine;

        if (!proc.Start())
        {
            proc.Dispose();
            EmbeddedPlayerOverlay.Visibility = Visibility.Collapsed;
            return false;
        }
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        _embeddedMpvProcess = proc;
        _embeddedMpvPipeName = pipeName;
        UpdateKeepAwakeState();
        LampaWebView.Visibility = Visibility.Hidden;
        _ = SuspendWebViewAsync();

        _playerLauncher.MonitorMpvProcess(proc, pipeName, request.TimelineHash);
        return true;
    }

    private void StopEmbeddedMpv(bool shuttingDown = false, bool userInitiated = true)
    {
        _embeddedMpvStoppedByUser = userInitiated;
        var proc = _embeddedMpvProcess;
        _embeddedMpvProcess = null;
        _embeddedMpvPipeName = null;

        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignore if already exited
            }
        }

        EmbeddedPlayerOverlay.Visibility = Visibility.Collapsed;
        SetEmbeddedPlayerBarVisible(true);
        EpisodesGroupBorder.Visibility = Visibility.Collapsed;
        _embeddedPlaylist = null;
        _embeddedPlaylistIndex = 0;

        if (shuttingDown)
        {
            PowerManager.SetKeepAwake(false);
            return;
        }

        ResumeWebViewIfSuspended();
        LampaWebView.Visibility = Visibility.Visible;
        UpdateKeepAwakeState();
        UpdateWebViewMemoryState();
        _ = FlushPendingProgressAfterResumeAsync();
        LampaWebView.Focus();
    }

    private async void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        await SendEmbeddedMpvCommandAsync("{\"command\":[\"cycle\",\"pause\"]}");
    }

    private async void SeekBackButton_Click(object sender, RoutedEventArgs e)
    {
        await SendEmbeddedMpvCommandAsync("{\"command\":[\"seek\",-10,\"relative\"]}");
    }

    private async void SeekForwardButton_Click(object sender, RoutedEventArgs e)
    {
        await SendEmbeddedMpvCommandAsync("{\"command\":[\"seek\",10,\"relative\"]}");
    }

    private async void SkipIntroButton_Click(object sender, RoutedEventArgs e)
    {
        await SendEmbeddedMpvCommandAsync("{\"command\":[\"seek\",85,\"relative\"]}");
    }

    private async void AudioTrackButton_Click(object sender, RoutedEventArgs e)
    {
        var pipe = _embeddedMpvPipeName;
        if (string.IsNullOrWhiteSpace(pipe))
        {
            return;
        }

        var tracks = await PlayerLauncher.QueryMpvTracksAsync(pipe, "audio");
        if (tracks.Count == 0)
        {
            await SendEmbeddedMpvCommandAsync("{\"command\":[\"cycle\",\"audio\"]}");
            return;
        }

        var menu = new ContextMenu();
        foreach (var track in tracks)
        {
            var item = new MenuItem
            {
                Header = track.DisplayName,
                IsCheckable = true,
                IsChecked = track.IsSelected
            };
            var trackId = track.Id;
            item.Click += async (_, _) =>
                await SendEmbeddedMpvCommandAsync($"{{\"command\":[\"set_property\",\"aid\",{trackId}]}}");
            menu.Items.Add(item);
        }

        menu.PlacementTarget = AudioTrackButton;
        menu.IsOpen = true;
    }

    private async void SubTrackButton_Click(object sender, RoutedEventArgs e)
    {
        var pipe = _embeddedMpvPipeName;
        if (string.IsNullOrWhiteSpace(pipe))
        {
            return;
        }

        var tracks = await PlayerLauncher.QueryMpvTracksAsync(pipe, "sub");
        if (tracks.Count == 0)
        {
            await SendEmbeddedMpvCommandAsync("{\"command\":[\"cycle\",\"sub\"]}");
            return;
        }

        var menu = new ContextMenu();
        var offItem = new MenuItem
        {
            Header = "Выключить субтитры",
            IsCheckable = true,
            IsChecked = tracks.All(t => !t.IsSelected)
        };
        offItem.Click += async (_, _) =>
            await SendEmbeddedMpvCommandAsync("{\"command\":[\"set_property\",\"sid\",\"no\"]}");
        menu.Items.Add(offItem);
        menu.Items.Add(new Separator());

        foreach (var track in tracks)
        {
            var item = new MenuItem
            {
                Header = track.DisplayName,
                IsCheckable = true,
                IsChecked = track.IsSelected
            };
            var trackId = track.Id;
            item.Click += async (_, _) =>
                await SendEmbeddedMpvCommandAsync($"{{\"command\":[\"set_property\",\"sid\",{trackId}]}}");
            menu.Items.Add(item);
        }

        menu.PlacementTarget = SubTrackButton;
        menu.IsOpen = true;
    }

    private async void NightAudioButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.EnableNightAudioMode = !_settings.EnableNightAudioMode;
        NightAudioButton.Content = _settings.EnableNightAudioMode ? "Ночной ✓" : "Ночной";
        await _settingsStore.SaveAsync(_settings);
        var cmd = _settings.EnableNightAudioMode
            ? "{\"command\":[\"set_property\",\"af\",\"lavfi=[dynaudnorm=f=150:g=15:p=0.9]\"]}"
            : "{\"command\":[\"set_property\",\"af\",\"\"]}";
        await SendEmbeddedMpvCommandAsync(cmd);
    }

    private void EpisodesButton_Click(object sender, RoutedEventArgs e)
    {
        var list = _embeddedPlaylist;
        if (list is not { Count: > 1 })
        {
            return;
        }

        var menu = new ContextMenu();
        for (var i = 0; i < list.Count; i++)
        {
            var ep = list[i];
            var idx = i;
            var item = new MenuItem
            {
                Header = $"{i + 1}. {ep.Title}",
                IsCheckable = true,
                IsChecked = i == _embeddedPlaylistIndex
            };
            item.Click += async (_, _) =>
            {
                _embeddedPlaylistIndex = idx;
                EmbeddedPlayerTitle.Text = ep.Title;
                await SendEmbeddedMpvCommandAsync($"{{\"command\":[\"playlist-play-index\",{idx}]}}");
            };
            menu.Items.Add(item);
        }

        menu.PlacementTarget = EpisodesButton;
        menu.IsOpen = true;
    }

    private void TogglePlayerBarButton_Click(object sender, RoutedEventArgs e)
    {
        SetEmbeddedPlayerBarVisible(EmbeddedPlayerTopBar.Visibility != Visibility.Visible);
    }

    private void SetEmbeddedPlayerBarVisible(bool visible)
    {
        EmbeddedPlayerTopBar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible || EmbeddedPlayerOverlay.Visibility != Visibility.Visible)
        {
            _playerHudHoverTimer.Stop();
            _hudRevealArmed = false;
            return;
        }

        _hudRevealArmed = !TryGetOverlayCursorPosition(out var pt) || pt.Y > 72;
        _playerHudHoverTimer.Start();
    }

    private void PlayerHudHoverTimer_Tick(object? sender, EventArgs e)
    {
        if (EmbeddedPlayerOverlay.Visibility != Visibility.Visible ||
            EmbeddedPlayerTopBar.Visibility == Visibility.Visible)
        {
            _playerHudHoverTimer.Stop();
            return;
        }

        if (!IsVisible || WindowState == WindowState.Minimized || !TryGetOverlayCursorPosition(out var pt))
        {
            return;
        }

        if (pt.Y > 72)
        {
            _hudRevealArmed = true;
            return;
        }

        if (_hudRevealArmed &&
            pt.X >= 0 && pt.X <= EmbeddedPlayerOverlay.ActualWidth &&
            pt.Y >= 0 && pt.Y <= 44)
        {
            SetEmbeddedPlayerBarVisible(true);
        }
    }

    private bool TryGetOverlayCursorPosition(out System.Windows.Point localPoint)
    {
        localPoint = default;
        if (!OperatingSystem.IsWindows() || !GetCursorPos(out var screenPt))
        {
            return false;
        }

        try
        {
            localPoint = EmbeddedPlayerOverlay.PointFromScreen(new System.Windows.Point(screenPt.X, screenPt.Y));
            return true;
        }
        catch
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    private async void CycleSpeedButton_Click(object sender, RoutedEventArgs e)
    {
        _speedIndex = (_speedIndex + 1) % PlaybackSpeeds.Length;
        var speed = PlaybackSpeeds[_speedIndex];
        SpeedButton.Content = FormattableString.Invariant($"{speed:0.##}x");
        await SendEmbeddedMpvCommandAsync(FormattableString.Invariant($"{{\"command\":[\"set_property\",\"speed\",{speed:0.##}]}}"));
    }

    private async void NextEpisodeButton_Click(object sender, RoutedEventArgs e)
    {
        await SendEmbeddedMpvCommandAsync("{\"command\":[\"playlist-next\"]}");
    }

    private Task SendEmbeddedMpvCommandAsync(string json)
    {
        return !string.IsNullOrWhiteSpace(_embeddedMpvPipeName)
            ? PlayerLauncher.SendMpvCommandAsync(_embeddedMpvPipeName, json)
            : Task.CompletedTask;
    }

    private void CloseEmbeddedPlayerButton_Click(object sender, RoutedEventArgs e)
    {
        StopEmbeddedMpv();
    }

    private void UpdateKeepAwakeState()
    {
        var active = _settings.PreventSleepDuringPlayback &&
                     (_embeddedMpvProcess is { HasExited: false } || _activeExternalPlayers > 0);
        PowerManager.SetKeepAwake(active);
    }

    private async void CoreWebView2_WebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        if (!LocalWebBridgeProxy.IsVirtualBridgeUrl(args.Request.Uri))
        {
            return;
        }

        using var deferral = args.GetDeferral();
        try
        {
            var headers = new List<KeyValuePair<string, string>>();
            foreach (var header in args.Request.Headers)
            {
                headers.Add(new KeyValuePair<string, string>(header.Key, header.Value));
            }

            System.IO.MemoryStream? bufferedBody = null;
            if (!args.Request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                !args.Request.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase) &&
                args.Request.Content is { } reqContent)
            {
                bufferedBody = new System.IO.MemoryStream();
                reqContent.CopyTo(bufferedBody);
                bufferedBody.Position = 0;
            }

            var proxied = await _bridgeProxy.ForwardAsync(
                args.Request.Method,
                args.Request.Uri,
                headers,
                bufferedBody,
                _settings);

            bufferedBody?.Dispose();

            if (proxied is not null && LampaWebView.CoreWebView2 is not null)
            {
                args.Response = LampaWebView.CoreWebView2.Environment.CreateWebResourceResponse(
                    proxied.ContentStream,
                    proxied.StatusCode,
                    proxied.ReasonPhrase,
                    proxied.RawHeaders);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Bridge proxy request failed for {Uri}", args.Request.Uri);
            if (LampaWebView.CoreWebView2 is not null)
            {
                args.Response = LampaWebView.CoreWebView2.Environment.CreateWebResourceResponse(
                    System.IO.Stream.Null,
                    502,
                    "Bad Gateway",
                    "Access-Control-Allow-Origin: *\r\nContent-Type: text/plain\r\n");
            }
        }
    }

    private void CoreWebView2_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        WebLoadingOverlay.Visibility = Visibility.Collapsed;

        if (e.IsSuccess || e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled)
        {
            NavigationErrorOverlay.Visibility = Visibility.Collapsed;
            LampaWebView.Focus();
            return;
        }

        _logger.LogWarning("Navigation failed for {Url}: {Status}", _settings.LampaUrl, e.WebErrorStatus);
        NavigationErrorDetails.Text =
            $"Текущий адрес: {_settings.LampaUrl}\nКод ошибки: {e.WebErrorStatus}\n\nЕсли провайдер блокирует домен или протокол, переключитесь на рабочее зеркало в 1 клик:";
        NavigationErrorOverlay.Visibility = Visibility.Visible;
    }

    private async void SwitchToBylampaButton_Click(object sender, RoutedEventArgs e)
    {
        await SwitchMirrorAsync("http://bylampa.online");
    }

    private async void SwitchToCfLampaButton_Click(object sender, RoutedEventArgs e)
    {
        await SwitchMirrorAsync("https://cf.lampa.mx");
    }

    private async Task SwitchMirrorAsync(string url)
    {
        _settings.LampaUrl = url;
        await _settingsStore.SaveAsync(_settings);
        NavigationErrorOverlay.Visibility = Visibility.Collapsed;
        LampaWebView.CoreWebView2?.Navigate(_settings.LampaUrl);
    }

    private void CoreWebView2_NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (PlayerLauncher.TryValidateStreamUrl(e.Uri, out var safeUri) && safeUri is not null)
        {
            e.Handled = true;
            if (safeUri.Host.Contains("lampa", StringComparison.OrdinalIgnoreCase))
            {
                LampaWebView.CoreWebView2?.Navigate(safeUri.AbsoluteUri);
            }
            else
            {
                Process.Start(new ProcessStartInfo(safeUri.AbsoluteUri) { UseShellExecute = true });
            }
        }
    }

    private void PlayerLauncher_ProgressUpdated(object? sender, PlaybackProgressUpdate update)
    {
        Dispatcher.InvokeAsync(async () =>
        {
            _pendingPlaybackProgress = update;

            if (!update.Ended &&
                EmbeddedPlayerOverlay.Visibility == Visibility.Visible &&
                update.DurationSeconds > 0)
            {
                var clockText = $"{FormatClock(update.TimeSeconds)} / {FormatClock(update.DurationSeconds)}";
                EmbeddedPlayerTimeText.Text = clockText;
                var pipe = _embeddedMpvPipeName;
                if (!string.IsNullOrWhiteSpace(pipe))
                {
                    var bufSec = await PlayerLauncher.QueryMpvBufferSecondsAsync(pipe);
                    if (bufSec is > 0.5 && EmbeddedPlayerOverlay.Visibility == Visibility.Visible)
                    {
                        EmbeddedPlayerTimeText.Text = $"{clockText} • Буфер {(int)bufSec.Value}с";
                    }
                }
            }

        if (update.Ended)
        {
            if (_embeddedMpvProcess is not null)
            {
                var earlyFail = !_embeddedMpvStoppedByUser &&
                                (DateTime.UtcNow - _embeddedMpvStartedUtc).TotalSeconds < 8 &&
                                update.TimeSeconds <= 0 &&
                                update.DurationSeconds <= 0 &&
                                update.ExitCode is not 0;
                StopEmbeddedMpv(userInitiated: false);

                if (earlyFail)
                {
                    string tail;
                    lock (_embeddedMpvStderrTail)
                    {
                        tail = string.Join("\n", _embeddedMpvStderrTail);
                    }
                    _logger.LogWarning("Embedded mpv exited early (code={Code}, safeMode={Safe}). Output:\n{Tail}",
                        update.ExitCode, _embeddedSafeRetryAttempted, tail);

                    if (!_embeddedSafeRetryAttempted &&
                        _lastEmbeddedPlayer is not null &&
                        _lastEmbeddedRequest is not null)
                    {
                        _logger.LogInformation("Retrying embedded mpv in safe fallback mode (direct URL, no tone-mapping/lavfi/hwdec).");
                        if (LaunchEmbeddedMpv(_lastEmbeddedPlayer, _lastEmbeddedRequest, safeFallbackMode: true))
                        {
                            return;
                        }
                    }

                    var answer = System.Windows.MessageBox.Show(
                        $"Встроенный плеер не смог открыть поток (код {update.ExitCode?.ToString() ?? "?"})." +
                        (string.IsNullOrWhiteSpace(tail) ? "" : $"\n\n{tail}") +
                        "\n\nОткрыть через встроенный веб-плеер Lampa?",
                        "LampaBox — Ошибка плеера",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);
                    if (answer == MessageBoxResult.Yes && LampaWebView.CoreWebView2 is not null)
                    {
                        await LampaWebView.CoreWebView2.ExecuteScriptAsync(
                            "if (window.__lampaBoxFallbackPlay) window.__lampaBoxFallbackPlay();");
                    }
                }
                return;
            }

            _activeExternalPlayers = Math.Max(0, _activeExternalPlayers - 1);
            UpdateKeepAwakeState();
            UpdateWebViewMemoryState();

            if (update.ExitCode is > 0 && update.TimeSeconds <= 0)
            {
                _logger.LogWarning("External player exited with error code {Code}.", update.ExitCode);
            }
        }

            var core = LampaWebView.CoreWebView2;
            if (core is null || (core.IsSuspended && !update.Ended))
            {
                return;
            }

            if (core.IsSuspended)
            {
                core.Resume();
            }

            await FlushPendingProgressAsync();
        });
    }

    private async Task FlushPendingProgressAfterResumeAsync()
    {
        var core = LampaWebView.CoreWebView2;
        if (core is null || _pendingPlaybackProgress is null)
        {
            return;
        }

        for (var i = 0; i < 10 && core.IsSuspended; i++)
        {
            await Task.Delay(100);
        }

        await FlushPendingProgressAsync();
    }

    private async Task FlushPendingProgressAsync()
    {
        var update = _pendingPlaybackProgress;
        if (update is null || LampaWebView.CoreWebView2 is null || LampaWebView.CoreWebView2.IsSuspended)
        {
            return;
        }

        _pendingPlaybackProgress = null;
        var hashJson = JsonSerializer.Serialize(update.TimelineHash ?? string.Empty);
        var js = FormattableString.Invariant(
            $"if (window.__lampaBoxUpdateProgress) window.__lampaBoxUpdateProgress({hashJson}, {update.TimeSeconds:F1}, {update.DurationSeconds:F1}, {(update.Ended ? "true" : "false")});");

        try
        {
            await LampaWebView.CoreWebView2.ExecuteScriptAsync(js);
        }
        catch
        {
            // Ignore if page is navigating
        }
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        UpdateWebViewMemoryState();
    }

    private void UpdateWebViewMemoryState()
    {
        var core = LampaWebView.CoreWebView2;
        if (core is null)
        {
            return;
        }

        var useLowMemory = !IsVisible ||
                           WindowState == WindowState.Minimized ||
                           _embeddedMpvProcess is { HasExited: false } ||
                           _activeExternalPlayers > 0;

        core.MemoryUsageTargetLevel = useLowMemory
            ? CoreWebView2MemoryUsageTargetLevel.Low
            : CoreWebView2MemoryUsageTargetLevel.Normal;
    }

    private void ResumeWebViewIfSuspended()
    {
        try
        {
            if (LampaWebView.CoreWebView2 is { IsSuspended: true } core)
            {
                core.Resume();
            }
        }
        catch
        {
            // Ignore transient resume state errors
        }
    }

    private async Task SuspendWebViewAsync()
    {
        try
        {
            var core = LampaWebView.CoreWebView2;
            if (core is null || core.IsSuspended || LampaWebView.Visibility == Visibility.Visible)
            {
                return;
            }

            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            await core.TrySuspendAsync();
            if (LampaWebView.Visibility == Visibility.Visible && core.IsSuspended)
            {
                core.Resume();
            }
        }
        catch
        {
            // Ignore transient suspend state errors
        }
    }

    private void TorrServerManager_StateChanged(object? sender, TorrServerState state)
    {
        Dispatcher.InvokeAsync(() =>
        {
            UpdateTorrServerIndicator(state);
            UpdateSetupBanner();
        });
    }

    private void UpdateTorrServerIndicator(TorrServerState state)
    {
        TorrServerStatusText.Text = $"TorrServer: {state.Message}";
        Brush dotBrush = state.Status switch
        {
            TorrServerStatus.Running or TorrServerStatus.ExternalRunning => (Brush)FindResource("AccentGreen"),
            TorrServerStatus.Starting => (Brush)FindResource("AccentYellow"),
            TorrServerStatus.MissingBinary or TorrServerStatus.Error => (Brush)FindResource("AccentRed"),
            _ => (Brush)FindResource("TextSecondary")
        };
        TorrServerDot.Fill = dotBrush;
        ClearTorrServerCacheButton.Visibility = state.Status is TorrServerStatus.Running or TorrServerStatus.ExternalRunning
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateSetupBanner()
    {
        var torrState = _torrServerManager.CurrentState.Status;
        var missingTorrServer = _settings.TorrServerMode == TorrServerMode.LocalManaged &&
                                torrState == TorrServerStatus.MissingBinary;
        var missingPlayer = _settings.PlayerMode == PlayerMode.EmbeddedMpv
            ? _playerLauncher.ResolveEmbeddedMpv(_settings) is null
            : _settings.PlayerMode != PlayerMode.BuiltInWeb && _playerLauncher.ResolvePlayer(_settings) is null;

        if (!missingTorrServer && !missingPlayer)
        {
            SetupBanner.Visibility = Visibility.Collapsed;
            return;
        }

        SetupBanner.Visibility = Visibility.Visible;
        InstallTorrServerButton.Visibility = missingTorrServer ? Visibility.Visible : Visibility.Collapsed;
        InstallMpvButton.Visibility = missingPlayer ? Visibility.Visible : Visibility.Collapsed;

        if (missingTorrServer && missingPlayer)
        {
            SetupBannerTitle.Text = "Осталось установить TorrServer и встроенный плеер MPV";
            SetupBannerSubtitle.Text = "Нажмите «Скачать TorrServer» и «Скачать встроенный MPV» — всё установится автоматически в папку приложения.";
        }
        else if (missingTorrServer)
        {
            SetupBannerTitle.Text = "Не найден TorrServer MatriX";
            SetupBannerSubtitle.Text = "Скачайте официальную сборку TorrServer с GitHub одним нажатием — она запустится автоматически в фоне.";
        }
        else
        {
            SetupBannerTitle.Text = "Внешний/встроенный плеер не найден — сейчас используется веб-плеер браузера";
            SetupBannerSubtitle.Text = "Нажмите «Скачать встроенный MPV» (поддержка 4K HDR, MKV и любых аудиодорожек) или выберите свой плеер в Настройках.";
        }
    }

    private void SyncTopBarControls()
    {
        ParserStatusText.Text = _settings.ParserEnabled
            ? ShortHost(_settings.ParserUrl)
            : "Парсер: выкл";
    }

    private static string? ReadJsonString(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => prop.ToString()
        };
    }

    private static string FormatClock(double totalSeconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, totalSeconds));
        return ts.TotalHours >= 1
            ? ts.ToString(@"hh\:mm\:ss")
            : ts.ToString(@"mm\:ss");
    }

    private static string ShortHost(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;
    }

    private async void InstallTorrServerButton_Click(object sender, RoutedEventArgs e)
    {
        InstallTorrServerButton.IsEnabled = false;
        SetupProgressBar.Visibility = Visibility.Visible;
        SetupProgressBar.IsIndeterminate = true;

        var progress = new Progress<DownloadProgress>(p =>
        {
            SetupBannerSubtitle.Text = p.Stage;
            if (p.Percentage is { } pct)
            {
                SetupProgressBar.IsIndeterminate = false;
                SetupProgressBar.Value = pct;
            }
        });

        try
        {
            var downloadedPath = await _installer.InstallLatestTorrServerAsync(progress: progress);
            _settings.TorrServerExecutablePath = downloadedPath;
            await _settingsStore.SaveAsync(_settings);

            await _torrServerManager.StartAsync(_settings);
            LampaWebView.CoreWebView2?.Reload();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "TorrServer auto-install failed.");
            System.Windows.MessageBox.Show(
                $"Не удалось скачать TorrServer:\n{ex.Message}",
                "LampaBox",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            SetupProgressBar.Visibility = Visibility.Collapsed;
            InstallTorrServerButton.IsEnabled = true;
            UpdateSetupBanner();
        }
    }

    private async void InstallMpvButton_Click(object sender, RoutedEventArgs e)
    {
        InstallMpvButton.IsEnabled = false;
        SetupProgressBar.Visibility = Visibility.Visible;
        SetupProgressBar.IsIndeterminate = true;

        var progress = new Progress<DownloadProgress>(p =>
        {
            SetupBannerSubtitle.Text = p.Stage;
            if (p.Percentage is { } pct)
            {
                SetupProgressBar.IsIndeterminate = false;
                SetupProgressBar.Value = pct;
            }
        });

        try
        {
            await _installer.InstallLatestMpvAsync(progress);
            _playerLauncher.InvalidateDiscoveryCache();
            await InjectOrRefreshBridgeScriptAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "mpv auto-install failed.");
            System.Windows.MessageBox.Show(
                $"Не удалось скачать MPV:\n{ex.Message}\n\nВы можете выбрать любой установленный плеер (VLC, PotPlayer, MPC-HC) в Настройках.",
                "LampaBox",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            SetupProgressBar.Visibility = Visibility.Collapsed;
            InstallMpvButton.IsEnabled = true;
            UpdateSetupBanner();
        }
    }

    private void DismissSetupBannerButton_Click(object sender, RoutedEventArgs e)
    {
        SetupBanner.Visibility = Visibility.Collapsed;
    }

    private async void TorrServerStatusButton_Click(object sender, RoutedEventArgs e)
    {
        var state = _torrServerManager.CurrentState;
        if (state.Status is TorrServerStatus.Running or TorrServerStatus.ExternalRunning)
        {
            var url = LocalWebBridgeProxy.GetEffectiveTorrServerBaseUrl(_settings);
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        if (state.Status == TorrServerStatus.MissingBinary && _settings.TorrServerMode == TorrServerMode.LocalManaged)
        {
            if (InstallTorrServerButton.IsEnabled)
            {
                SetupBanner.Visibility = Visibility.Visible;
                InstallTorrServerButton.Visibility = Visibility.Visible;
                InstallTorrServerButton_Click(sender, e);
            }
        }
        else
        {
            await _torrServerManager.StartAsync(_settings);
        }
    }

    private void HomeButton_Click(object sender, RoutedEventArgs e)
    {
        StopEmbeddedMpv();
        LampaWebView.CoreWebView2?.Navigate(_settings.LampaUrl);
    }

    private void ReloadButton_Click(object sender, RoutedEventArgs e)
    {
        LampaWebView.CoreWebView2?.Reload();
    }

    private void FullscreenButton_Click(object sender, RoutedEventArgs e)
    {
        SetFullscreen(!_isFullscreen);
    }

    private async void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var detectedPlayers = _playerLauncher.DiscoverInstalledPlayers(forceRefresh: true);
        var dialog = new SettingsWindow(_settings, detectedPlayers, _playerLauncher, _installer, _updateService, _torrServerClient)
        {
            Owner = this
        };

        if (dialog.ShowDialog() == true)
        {
            var oldMode = _settings.TorrServerMode;
            var oldRemote = _settings.RemoteTorrServerUrl;
            var oldPort = _settings.TorrServerPort;
            var oldExe = _settings.TorrServerExecutablePath;
            var oldRam = _settings.UseRamCache;
            var oldCacheMb = _settings.RamCacheMb;
            var oldUrl = _settings.LampaUrl;
            var oldParserEnabled = _settings.ParserEnabled;
            var oldParserUrl = _settings.ParserUrl;
            var oldParserKey = _settings.ParserApiKey;
            var oldAutoConfig = _settings.AutoConfigureLampa;
            var oldForceBridge = _settings.ForceBridgeSettings;

            _settings = dialog.UpdatedSettings;
            await _settingsStore.SaveAsync(_settings);

            _gamepadNavigator.IsEnabled = _settings.EnableGamepadNavigation;
            _playerLauncher.InvalidateDiscoveryCache();
            SyncTopBarControls();
            ResumeWebViewIfSuspended();
            await InjectOrRefreshBridgeScriptAsync(forceApplyNow: dialog.ApplyConfigToLampaNow);

            var torrChanged = oldMode != _settings.TorrServerMode ||
                              !string.Equals(oldRemote, _settings.RemoteTorrServerUrl, StringComparison.OrdinalIgnoreCase) ||
                              oldPort != _settings.TorrServerPort ||
                              !string.Equals(oldExe, _settings.TorrServerExecutablePath, StringComparison.OrdinalIgnoreCase) ||
                              oldRam != _settings.UseRamCache ||
                              oldCacheMb != _settings.RamCacheMb;

            var parserOrBridgeChanged = oldParserEnabled != _settings.ParserEnabled ||
                                        !string.Equals(oldParserUrl, _settings.ParserUrl, StringComparison.OrdinalIgnoreCase) ||
                                        !string.Equals(oldParserKey, _settings.ParserApiKey, StringComparison.Ordinal) ||
                                        oldAutoConfig != _settings.AutoConfigureLampa ||
                                        oldForceBridge != _settings.ForceBridgeSettings;

            var shouldStartTorr = (_settings.AutoStartTorrServer || _settings.TorrServerMode == TorrServerMode.RemoteUrl) &&
                                (torrChanged || _torrServerManager.CurrentState.Status == TorrServerStatus.Stopped);

            if (shouldStartTorr)
            {
                if (torrChanged)
                {
                    await _torrServerManager.StopAsync();
                }
                await _torrServerManager.StartAsync(_settings);
            }

            if (!string.Equals(oldUrl, _settings.LampaUrl, StringComparison.OrdinalIgnoreCase))
            {
                LampaWebView.CoreWebView2?.Navigate(_settings.LampaUrl);
            }
            else if (!dialog.ApplyConfigToLampaNow && (torrChanged || parserOrBridgeChanged))
            {
                LampaWebView.CoreWebView2?.Reload();
            }

            UpdateSetupBanner();
        }
    }

    private void DownloadWebView2Button_Click(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo("https://developer.microsoft.com/en-us/microsoft-edge/webview2/")
        {
            UseShellExecute = true
        });
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var isAltEnter = e.Key == Key.System
                         && e.SystemKey == Key.Enter
                         && (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt;

        if (e.Key == Key.F11 || isAltEnter)
        {
            SetFullscreen(!_isFullscreen);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (EmbeddedPlayerOverlay.Visibility == Visibility.Visible)
            {
                StopEmbeddedMpv();
                e.Handled = true;
            }
            // Do not exit fullscreen on Esc: let Lampa handle Back navigation inside fullscreen.
        }
        else if (EmbeddedPlayerOverlay.Visibility == Visibility.Visible)
        {
            switch (e.Key)
            {
                case Key.Space:
                    _ = SendEmbeddedMpvCommandAsync("{\"command\":[\"cycle\",\"pause\"]}");
                    e.Handled = true;
                    break;
                case Key.Left:
                    _ = SendEmbeddedMpvCommandAsync("{\"command\":[\"seek\",-10,\"relative\"]}");
                    e.Handled = true;
                    break;
                case Key.Right:
                    _ = SendEmbeddedMpvCommandAsync("{\"command\":[\"seek\",10,\"relative\"]}");
                    e.Handled = true;
                    break;
                case Key.Up:
                    _ = SendEmbeddedMpvCommandAsync("{\"command\":[\"add\",\"volume\",5]}");
                    e.Handled = true;
                    break;
                case Key.Down:
                    _ = SendEmbeddedMpvCommandAsync("{\"command\":[\"add\",\"volume\",-5]}");
                    e.Handled = true;
                    break;
                case Key.M:
                    _ = SendEmbeddedMpvCommandAsync("{\"command\":[\"cycle\",\"mute\"]}");
                    e.Handled = true;
                    break;
                case Key.A:
                    _ = SendEmbeddedMpvCommandAsync("{\"command\":[\"cycle\",\"audio\"]}");
                    e.Handled = true;
                    break;
                case Key.S:
                    _ = SendEmbeddedMpvCommandAsync("{\"command\":[\"cycle\",\"sub\"]}");
                    e.Handled = true;
                    break;
                case Key.I:
                    _ = SendEmbeddedMpvCommandAsync("{\"command\":[\"seek\",85,\"relative\"]}");
                    e.Handled = true;
                    break;
                case Key.N:
                    _ = SendEmbeddedMpvCommandAsync("{\"command\":[\"playlist-next\"]}");
                    e.Handled = true;
                    break;
                case Key.H:
                    SetEmbeddedPlayerBarVisible(EmbeddedPlayerTopBar.Visibility != Visibility.Visible);
                    e.Handled = true;
                    break;
            }
        }
    }

    private void SetFullscreen(bool enable)
    {
        if (_isFullscreen == enable)
        {
            return;
        }

        _isFullscreen = enable;
        if (enable)
        {
            _previousWindowState = WindowState;
            _previousWindowStyle = WindowStyle;
            TopToolbar.Visibility = Visibility.Collapsed;
            // Reset through Normal so WPF reliably covers the taskbar when already maximized.
            if (WindowState == WindowState.Maximized)
            {
                WindowState = WindowState.Normal;
            }
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
            _ = ShowFullscreenHintAsync();
        }
        else
        {
            _fullscreenHintVersion++;
            FullscreenHintToast.Visibility = Visibility.Collapsed;
            TopToolbar.Visibility = Visibility.Visible;
            WindowStyle = _previousWindowStyle;
            WindowState = _previousWindowState == WindowState.Minimized ? WindowState.Normal : _previousWindowState;
        }
    }

    private async Task ShowFullscreenHintAsync()
    {
        var version = ++_fullscreenHintVersion;
        FullscreenHintToast.Visibility = Visibility.Visible;
        await Task.Delay(2500);
        if (_isFullscreen && _fullscreenHintVersion == version)
        {
            FullscreenHintToast.Visibility = Visibility.Collapsed;
        }
    }

    private void InitializeTrayIcon()
    {
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Открыть LampaBox", null, (_, _) => Dispatcher.Invoke(RestoreFromTray));
        menu.Items.Add("Выход (остановить TorrServer)", null, (_, _) => Dispatcher.Invoke(ForceExit));

        Icon trayIcon;
        try
        {
            using var iconStream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"))?.Stream;
            trayIcon = iconStream is not null ? new Icon(iconStream) : SystemIcons.Application;
        }
        catch
        {
            trayIcon = SystemIcons.Application;
        }

        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = trayIcon,
            Text = "LampaBox",
            Visible = false,
            ContextMenuStrip = menu
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreFromTray);
    }

    private void RestoreFromTray()
    {
        ResumeWebViewIfSuspended();
        LampaWebView.Visibility = Visibility.Visible;
        Show();
        WindowState = _isFullscreen ? WindowState.Maximized : (_stateBeforeTray == WindowState.Minimized ? WindowState.Normal : _stateBeforeTray);
        Activate();
        UpdateWebViewMemoryState();
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
        }
    }

    internal void ForceExit()
    {
        _allowClose = true;
        Close();
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (!_allowClose && _settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            _stateBeforeTray = WindowState;
            LampaWebView.Visibility = Visibility.Hidden;
            Hide();
            _ = SuspendWebViewAsync();
            if (_trayIcon is not null)
            {
                _trayIcon.Visible = true;
            }
            return;
        }

        _statsTimer.Stop();
        _playerHudHoverTimer.Stop();
        _gamepadNavigator.Dispose();
        StopEmbeddedMpv(shuttingDown: true);
        PowerManager.SetKeepAwake(false);

        try
        {
            LampaWebView.Dispose();
        }
        catch
        {
            // Ignore disposal errors on shutdown
        }

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        System.Windows.Application.Current.Shutdown();
    }
}
