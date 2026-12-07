using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LampaBox.App.Native;
using LampaBox.Core.Bridge;
using LampaBox.Core.Models;
using LampaBox.Core.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace LampaBox.App;

public partial class MainWindow : Window
{
    private readonly AppPaths _paths;
    private readonly ISettingsStore _settingsStore;
    private readonly TorrServerManager _torrServerManager;
    private readonly GitHubReleaseInstaller _installer;
    private readonly AppUpdateService _updateService;
    private readonly LocalWebBridgeProxy _bridgeProxy;
    private readonly PlayerLauncher _playerLauncher;
    private readonly ILogger<MainWindow> _logger;

    private AppSettings _settings;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private bool _isFullscreen;
    private WindowState _previousWindowState = WindowState.Normal;
    private WindowStyle _previousWindowStyle = WindowStyle.SingleBorderWindow;
    private bool _allowClose;
    private bool _isInitializingUi;
    private string? _bridgeScriptId;

    public MainWindow(
        AppPaths paths,
        ISettingsStore settingsStore,
        TorrServerManager torrServerManager,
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

        Loaded += MainWindow_Loaded;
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

        await InitializeBackendAndWebViewAsync();
    }

    private async Task InitializeBackendAndWebViewAsync()
    {
        if (_settings.AutoStartTorrServer)
        {
            await _torrServerManager.StartAsync(_settings);
        }
        else
        {
            UpdateTorrServerIndicator(_torrServerManager.CurrentState);
        }

        UpdateSetupBanner();
        _ = CheckAndStageAppUpdateAsync();
        await InitializeWebViewAsync();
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
            var env = await CoreWebView2Environment.CreateAsync(
                userDataFolder: _paths.WebView2ProfileDirectory);

            await LampaWebView.EnsureCoreWebView2Async(env);

            var core = LampaWebView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = true;
            core.Settings.IsPinchZoomEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsSwipeNavigationEnabled = false;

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

    private async Task InjectOrRefreshBridgeScriptAsync()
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

        var hasExternalPlayer = _playerLauncher.ResolvePlayer(_settings) is not null;
        var script = LampaBridgeScript.BuildInitializationScript(_settings, hasExternalPlayer);
        _bridgeScriptId = await LampaWebView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(script);

        var intercept = hasExternalPlayer && _settings.PlayerMode != PlayerMode.BuiltInWeb;
        await LampaWebView.CoreWebView2.ExecuteScriptAsync(
            $"if (window.__lampaBoxSetIntercept) window.__lampaBoxSetIntercept({(intercept ? "true" : "false")});");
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
                var url = root.TryGetProperty("url", out var urlProp) ? urlProp.GetString() : null;
                var title = root.TryGetProperty("title", out var titleProp) ? titleProp.GetString() : "LampaBox";
                double? startSeconds = root.TryGetProperty("startSeconds", out var startProp) && startProp.TryGetDouble(out var sec)
                    ? sec
                    : null;
                var timelineHash = root.TryGetProperty("timelineHash", out var hashProp) ? hashProp.GetString() : null;

                if (!string.IsNullOrWhiteSpace(url))
                {
                    var directUrl = LocalWebBridgeProxy.RewriteVirtualStreamUrlForPlayer(url, _settings.TorrServerPort);
                    var launched = await _playerLauncher.LaunchAsync(
                        new PlayMediaRequest(directUrl, title ?? "LampaBox", startSeconds, timelineHash),
                        _settings);

                    if (!launched)
                    {
                        _logger.LogWarning("External player failed to launch; falling back to Lampa web player.");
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
            if (args.Request.Content is { } reqContent)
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
            if (LampaWebView.CoreWebView2 is null)
            {
                return;
            }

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
        });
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
    }

    private void UpdateSetupBanner()
    {
        var torrState = _torrServerManager.CurrentState.Status;
        var missingTorrServer = torrState == TorrServerStatus.MissingBinary;
        var missingPlayer = _settings.PlayerMode != PlayerMode.BuiltInWeb && _playerLauncher.ResolvePlayer(_settings) is null;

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
            SetupBannerTitle.Text = "Осталось установить TorrServer и внешний плеер mpv.net";
            SetupBannerSubtitle.Text = "Нажмите «Скачать TorrServer» и «Скачать плеер (mpv.net)» — всё установится автоматически в папку приложения.";
        }
        else if (missingTorrServer)
        {
            SetupBannerTitle.Text = "Не найден TorrServer MatriX";
            SetupBannerSubtitle.Text = "Скачайте официальную сборку TorrServer с GitHub одним нажатием — она запустится автоматически в фоне.";
        }
        else
        {
            SetupBannerTitle.Text = "Внешний плеер не найден — сейчас используется веб-плеер браузера";
            SetupBannerSubtitle.Text = "Нажмите «Скачать плеер (mpv.net)» (поддержка 4K HDR, MKV и любых аудиодорожек) или выберите свой плеер в Настройках.";
        }
    }

    private void SyncTopBarControls()
    {
        _isInitializingUi = true;
        try
        {
            ParserStatusText.Text = _settings.ParserEnabled
                ? $"Парсер: {ShortHost(_settings.ParserUrl)}"
                : "Парсер: выкл";

            PlayerQuickSelector.SelectedIndex = _settings.PlayerMode == PlayerMode.BuiltInWeb ? 1 : 0;
        }
        finally
        {
            _isInitializingUi = false;
        }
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
            await _installer.InstallLatestMpvNetAsync(progress);
            await InjectOrRefreshBridgeScriptAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "mpv.net auto-install failed.");
            System.Windows.MessageBox.Show(
                $"Не удалось скачать плеер mpv.net:\n{ex.Message}\n\nВы можете выбрать любой установленный плеер (VLC, PotPlayer, MPC-HC) в Настройках.",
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
            Process.Start(new ProcessStartInfo($"http://127.0.0.1:{state.Port}") { UseShellExecute = true });
        }
        else if (state.Status == TorrServerStatus.MissingBinary)
        {
            InstallTorrServerButton_Click(sender, e);
        }
        else
        {
            await _torrServerManager.StartAsync(_settings);
        }
    }

    private async void PlayerQuickSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingUi || PlayerQuickSelector.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        var tag = item.Tag as string;
        _settings.PlayerMode = tag == "Web"
            ? PlayerMode.BuiltInWeb
            : string.IsNullOrWhiteSpace(_settings.CustomPlayerPath)
                ? PlayerMode.ExternalMpv
                : PlayerMode.ExternalCustom;

        await _settingsStore.SaveAsync(_settings);
        await InjectOrRefreshBridgeScriptAsync();
        UpdateSetupBanner();
    }

    private void HomeButton_Click(object sender, RoutedEventArgs e)
    {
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
        var detectedPlayers = _playerLauncher.DiscoverInstalledPlayers();
        var dialog = new SettingsWindow(_settings, detectedPlayers, _installer, _updateService)
        {
            Owner = this
        };

        if (dialog.ShowDialog() == true)
        {
            var oldPort = _settings.TorrServerPort;
            var oldExe = _settings.TorrServerExecutablePath;
            var oldRam = _settings.UseRamCache;
            var oldCacheMb = _settings.RamCacheMb;
            var oldUrl = _settings.LampaUrl;

            _settings = dialog.UpdatedSettings;
            await _settingsStore.SaveAsync(_settings);

            SyncTopBarControls();
            await InjectOrRefreshBridgeScriptAsync();

            var torrChanged = oldPort != _settings.TorrServerPort ||
                              !string.Equals(oldExe, _settings.TorrServerExecutablePath, StringComparison.OrdinalIgnoreCase) ||
                              oldRam != _settings.UseRamCache ||
                              oldCacheMb != _settings.RamCacheMb;

            var shouldStartTorr = _settings.AutoStartTorrServer &&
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
            else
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
        if (e.Key == Key.F11)
        {
            SetFullscreen(!_isFullscreen);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _isFullscreen)
        {
            SetFullscreen(false);
            e.Handled = true;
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
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
            _ = ShowFullscreenHintAsync();
        }
        else
        {
            FullscreenHintToast.Visibility = Visibility.Collapsed;
            TopToolbar.Visibility = Visibility.Visible;
            WindowStyle = _previousWindowStyle;
            WindowState = _previousWindowState == WindowState.Minimized ? WindowState.Normal : _previousWindowState;
        }
    }

    private async Task ShowFullscreenHintAsync()
    {
        FullscreenHintToast.Visibility = Visibility.Visible;
        await Task.Delay(2500);
        if (_isFullscreen)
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
            var iconStream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"))?.Stream;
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
        Show();
        WindowState = WindowState.Normal;
        Activate();
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
        }
    }

    private void ForceExit()
    {
        _allowClose = true;
        Close();
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (!_allowClose && _settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            if (_trayIcon is not null)
            {
                _trayIcon.Visible = true;
            }
            return;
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
