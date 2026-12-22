using System.Windows;
using System.Windows.Controls;
using LampaBox.App.Native;
using LampaBox.Core.Bridge;
using LampaBox.Core.Models;
using LampaBox.Core.Services;

namespace LampaBox.App;

public partial class SettingsWindow : Window
{
    private readonly PlayerLauncher _playerLauncher;
    private readonly GitHubReleaseInstaller _installer;
    private readonly AppUpdateService _updateService;
    private readonly ITorrServerClient _torrServerClient;
    private IReadOnlyList<DetectedPlayer> _detectedPlayers;

    public SettingsWindow(
        AppSettings current,
        IReadOnlyList<DetectedPlayer> detectedPlayers,
        PlayerLauncher playerLauncher,
        GitHubReleaseInstaller installer,
        AppUpdateService updateService,
        ITorrServerClient torrServerClient)
    {
        InitializeComponent();
        WindowDwm.ApplyDarkTitleBar(this);

        _detectedPlayers = detectedPlayers;
        _playerLauncher = playerLauncher;
        _installer = installer;
        _updateService = updateService;
        _torrServerClient = torrServerClient;

        UpdatedSettings = Clone(current);
        PopulateFields(UpdatedSettings);
    }

    public AppSettings UpdatedSettings { get; private set; }
    public bool ApplyConfigToLampaNow { get; private set; }

    private void PopulateFields(AppSettings s)
    {
        LampaUrlBox.Text = s.LampaUrl;
        AutoSwitchDeadMirrorCheck.IsChecked = s.AutoSwitchDeadMirror;
        AutoConfigureLampaCheck.IsChecked = s.AutoConfigureLampa;
        ForceBridgeSettingsCheck.IsChecked = s.ForceBridgeSettings;
        AutoCheckUpdatesCheck.IsChecked = s.AutoCheckUpdates;
        StartFullscreenCheck.IsChecked = s.StartFullscreen;
        MinimizeToTrayCheck.IsChecked = s.MinimizeToTrayOnClose;
        AppVersionText.Text = $"Текущая версия: v{AppUpdateService.GetCurrentAppVersion().ToString(3)}";

        TorrServerModeCombo.SelectedIndex = s.TorrServerMode == TorrServerMode.RemoteUrl ? 1 : 0;
        RemoteTorrServerUrlBox.Text = s.RemoteTorrServerUrl;
        AutoStartTorrServerCheck.IsChecked = s.AutoStartTorrServer;
        TorrServerPortBox.Text = s.TorrServerPort.ToString();
        RamCacheMbBox.Text = s.RamCacheMb.ToString();
        UseRamCacheCheck.IsChecked = s.UseRamCache;
        TorrServerPathBox.Text = s.TorrServerExecutablePath ?? string.Empty;

        ParserEnabledCheck.IsChecked = s.ParserEnabled;
        ParserUrlBox.Text = s.ParserUrl;
        ParserApiKeyBox.Text = s.ParserApiKey ?? string.Empty;

        PlayerModeCombo.SelectedIndex = s.PlayerMode switch
        {
            PlayerMode.EmbeddedMpv => 0,
            PlayerMode.ExternalMpv => 1,
            PlayerMode.ExternalCustom => 2,
            PlayerMode.BuiltInWeb => 3,
            _ => 0
        };

        CustomPlayerPathBox.Text = s.CustomPlayerPath ?? string.Empty;
        FullscreenPlayerCheck.IsChecked = s.FullscreenPlayer;
        PreventSleepCheck.IsChecked = s.PreventSleepDuringPlayback;
        EnableGamepadCheck.IsChecked = s.EnableGamepadNavigation;

        DetectedPlayersText.Text = _detectedPlayers.Count > 0
            ? "Найдены плееры на ПК: " + string.Join(", ", _detectedPlayers.Select(p => p.Name))
            : "Внешние плееры (MPV / PotPlayer / MPC-HC / VLC) не найдены — нажмите «Скачать MPV».";

        UpdateTorrServerModePanels();
        UpdateCustomPathEnabledState();
    }

    private void TorrServerModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateTorrServerModePanels();
    }

    private void UpdateTorrServerModePanels()
    {
        if (LocalTorrServerPanel is null || RemoteTorrServerPanel is null)
        {
            return;
        }

        var isRemote = TorrServerModeCombo.SelectedIndex == 1;
        RemoteTorrServerPanel.Visibility = isRemote ? Visibility.Visible : Visibility.Collapsed;
        LocalTorrServerPanel.Visibility = isRemote ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdatesBtn.IsEnabled = false;
        CheckUpdatesBtn.Content = "Проверка...";
        try
        {
            var update = await _updateService.CheckForUpdateAsync();
            if (update is null)
            {
                System.Windows.MessageBox.Show(
                    $"У вас установлена актуальная версия (v{AppUpdateService.GetCurrentAppVersion().ToString(3)}).",
                    "Обновления LampaBox",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var answer = System.Windows.MessageBox.Show(
                $"Доступна новая версия {update.TagName}. Скачать и установить сейчас?",
                "Обновления LampaBox",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (answer == MessageBoxResult.Yes)
            {
                CheckUpdatesBtn.Content = "Скачивание...";
                var staged = await _updateService.DownloadUpdateAsync(update);
                if (System.Windows.Application.Current is App app)
                {
                    app.PendingUpdatePath = staged;
                    app.PendingUpdateRelaunch = true;
                }
                DialogResult = false;
                Close();
                if (Owner is MainWindow main)
                {
                    main.ForceExit();
                }
                else
                {
                    System.Windows.Application.Current.Shutdown();
                }
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"Не удалось проверить обновления:\n{ex.Message}",
                "Обновления LampaBox",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            CheckUpdatesBtn.Content = "Проверить обновления";
            CheckUpdatesBtn.IsEnabled = true;
        }
    }

    private async void ClearCacheBtn_Click(object sender, RoutedEventArgs e)
    {
        ClearCacheBtn.IsEnabled = false;
        ClearCacheBtn.Content = "Очистка...";
        try
        {
            var tempSettings = BuildSettingsFromForm();
            var url = LocalWebBridgeProxy.GetEffectiveTorrServerBaseUrl(tempSettings);
            var removed = await _torrServerClient.ClearAllTorrentsAsync(url);
            System.Windows.MessageBox.Show(
                removed > 0 ? $"Удалено активных торрентов: {removed}." : "Активных торрентов не найдено (либо TorrServer не запущен).",
                "TorrServer",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        finally
        {
            ClearCacheBtn.Content = "Очистить активные торренты / кэш TorrServer";
            ClearCacheBtn.IsEnabled = true;
        }
    }

    private void MirrorPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string url)
        {
            LampaUrlBox.Text = url;
        }
    }

    private void ParserPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string url)
        {
            ParserUrlBox.Text = url;
        }
    }

    private void PlayerModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateCustomPathEnabledState();
    }

    private void UpdateCustomPathEnabledState()
    {
        if (CustomPlayerPathBox is null)
        {
            return;
        }

        CustomPlayerPathBox.IsEnabled = PlayerModeCombo.SelectedIndex == 2;
    }

    private void BrowseTorrServer_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "TorrServer (*.exe)|*.exe|Все файлы (*.*)|*.*",
            Title = "Выберите файл TorrServer"
        };

        if (dlg.ShowDialog() == true)
        {
            TorrServerPathBox.Text = dlg.FileName;
        }
    }

    private async void DownloadTorrServer_Click(object sender, RoutedEventArgs e)
    {
        DownloadTorrServerBtn.IsEnabled = false;
        DownloadTorrServerBtn.Content = "Загрузка...";
        try
        {
            var path = await _installer.InstallLatestTorrServerAsync();
            TorrServerPathBox.Text = path;
            System.Windows.MessageBox.Show(
                $"TorrServer успешно скачан:\n{path}",
                "LampaBox",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"Ошибка скачивания TorrServer:\n{ex.Message}",
                "LampaBox",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            DownloadTorrServerBtn.Content = "Скачать";
            DownloadTorrServerBtn.IsEnabled = true;
        }
    }

    private void BrowsePlayer_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Исполняемые файлы (*.exe)|*.exe|Все файлы (*.*)|*.*",
            Title = "Выберите внешний видеоплеер"
        };

        if (dlg.ShowDialog() == true)
        {
            CustomPlayerPathBox.Text = dlg.FileName;
            PlayerModeCombo.SelectedIndex = 2;
        }
    }

    private void UsePotPlayer_Click(object sender, RoutedEventArgs e)
    {
        _detectedPlayers = _playerLauncher.DiscoverInstalledPlayers(forceRefresh: true);
        var pot = _detectedPlayers.FirstOrDefault(p =>
            p.Name.Equals("PotPlayer", StringComparison.OrdinalIgnoreCase));

        if (pot is not null)
        {
            CustomPlayerPathBox.Text = pot.ExecutablePath;
            PlayerModeCombo.SelectedIndex = 2;
            DetectedPlayersText.Text = $"Выбран PotPlayer: {pot.ExecutablePath}";
            return;
        }

        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://potplayer.daum.net/")
        {
            UseShellExecute = true
        });
        System.Windows.MessageBox.Show(
            "Открыл официальный сайт PotPlayer.\n\nУстановите PotPlayer (64-bit), затем откройте Настройки LampaBox и снова нажмите «Подключить / Скачать PotPlayer» — путь подставится автоматически.",
            "PotPlayer",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private async void DownloadPlayer_Click(object sender, RoutedEventArgs e)
    {
        DownloadPlayerBtn.IsEnabled = false;
        DownloadPlayerBtn.Content = "Загрузка...";
        try
        {
            var path = await _installer.InstallLatestMpvAsync();
            DetectedPlayersText.Text = "Встроенный MPV установлен: " + path;
            System.Windows.MessageBox.Show(
                $"Плеер MPV успешно установлен:\n{path}",
                "LampaBox",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"Ошибка скачивания MPV:\n{ex.Message}",
                "LampaBox",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            DownloadPlayerBtn.Content = "Скачать MPV";
            DownloadPlayerBtn.IsEnabled = true;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        CommitAndClose(applyToLampaNow: false);
    }

    private void SaveAndApplyToLampa_Click(object sender, RoutedEventArgs e)
    {
        CommitAndClose(applyToLampaNow: true);
    }

    private void CommitAndClose(bool applyToLampaNow)
    {
        if (!TryValidateForm(out var built))
        {
            return;
        }

        UpdatedSettings = built;
        ApplyConfigToLampaNow = applyToLampaNow;
        DialogResult = true;
        Close();
    }

    private bool TryValidateForm(out AppSettings built)
    {
        built = new AppSettings();
        if (!int.TryParse(TorrServerPortBox.Text.Trim(), out var port) || port is < 1024 or > 65535)
        {
            System.Windows.MessageBox.Show("Укажите корректный порт TorrServer (1024–65535).", "Проверка", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (!int.TryParse(RamCacheMbBox.Text.Trim(), out var cacheMb) || cacheMb is < 16 or > 4096)
        {
            System.Windows.MessageBox.Show("Размер кэша должен быть от 16 до 4096 МБ.", "Проверка", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (TorrServerModeCombo.SelectedIndex == 1 &&
            (!Uri.TryCreate(RemoteTorrServerUrlBox.Text.Trim(), UriKind.Absolute, out var remoteUri) ||
             (remoteUri.Scheme != Uri.UriSchemeHttp && remoteUri.Scheme != Uri.UriSchemeHttps)))
        {
            System.Windows.MessageBox.Show("Укажите корректный URL удалённого TorrServer (например http://192.168.1.50:8090).", "Проверка", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (PlayerModeCombo.SelectedIndex == 2)
        {
            var customPath = CustomPlayerPathBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(customPath) || !System.IO.File.Exists(customPath))
            {
                System.Windows.MessageBox.Show(
                    "Для режима «Внешний плеер (свой путь)» укажите существующий .exe файл плеера (например PotPlayerMini64.exe).",
                    "Проверка",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return false;
            }
        }

        built = BuildSettingsFromForm();
        return true;
    }

    private AppSettings BuildSettingsFromForm()
    {
        _ = int.TryParse(TorrServerPortBox.Text.Trim(), out var port);
        _ = int.TryParse(RamCacheMbBox.Text.Trim(), out var cacheMb);

        var mode = PlayerModeCombo.SelectedIndex switch
        {
            1 => PlayerMode.ExternalMpv,
            2 => PlayerMode.ExternalCustom,
            3 => PlayerMode.BuiltInWeb,
            _ => PlayerMode.EmbeddedMpv
        };

        return new AppSettings
        {
            ConfigVersion = AppSettings.CurrentConfigVersion,
            LampaUrl = string.IsNullOrWhiteSpace(LampaUrlBox.Text) ? AppSettings.DefaultLampaUrl : LampaUrlBox.Text.Trim(),
            AutoSwitchDeadMirror = AutoSwitchDeadMirrorCheck.IsChecked == true,
            AutoConfigureLampa = AutoConfigureLampaCheck.IsChecked == true,
            ForceBridgeSettings = ForceBridgeSettingsCheck.IsChecked == true,
            AutoCheckUpdates = AutoCheckUpdatesCheck.IsChecked == true,
            StartFullscreen = StartFullscreenCheck.IsChecked == true,
            MinimizeToTrayOnClose = MinimizeToTrayCheck.IsChecked == true,
            TorrServerMode = TorrServerModeCombo.SelectedIndex == 1 ? TorrServerMode.RemoteUrl : TorrServerMode.LocalManaged,
            RemoteTorrServerUrl = string.IsNullOrWhiteSpace(RemoteTorrServerUrlBox.Text) ? "http://192.168.1.50:8090" : RemoteTorrServerUrlBox.Text.Trim(),
            AutoStartTorrServer = AutoStartTorrServerCheck.IsChecked == true,
            TorrServerPort = port is >= 1024 and <= 65535 ? port : 8090,
            RamCacheMb = cacheMb is >= 16 and <= 4096 ? cacheMb : 128,
            UseRamCache = UseRamCacheCheck.IsChecked == true,
            TorrServerExecutablePath = string.IsNullOrWhiteSpace(TorrServerPathBox.Text) ? null : TorrServerPathBox.Text.Trim(),
            ParserEnabled = ParserEnabledCheck.IsChecked == true,
            ParserType = "jackett",
            ParserUrl = string.IsNullOrWhiteSpace(ParserUrlBox.Text) ? AppSettings.DefaultParserUrl : ParserUrlBox.Text.Trim(),
            ParserApiKey = string.IsNullOrWhiteSpace(ParserApiKeyBox.Text) ? null : ParserApiKeyBox.Text.Trim(),
            PlayerMode = mode,
            CustomPlayerPath = string.IsNullOrWhiteSpace(CustomPlayerPathBox.Text) ? null : CustomPlayerPathBox.Text.Trim(),
            FullscreenPlayer = FullscreenPlayerCheck.IsChecked == true,
            PreventSleepDuringPlayback = PreventSleepCheck.IsChecked == true,
            EnableGamepadNavigation = EnableGamepadCheck.IsChecked == true
        };
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private static AppSettings Clone(AppSettings s) => new()
    {
        ConfigVersion = s.ConfigVersion,
        LampaUrl = s.LampaUrl,
        AutoSwitchDeadMirror = s.AutoSwitchDeadMirror,
        TorrServerMode = s.TorrServerMode,
        RemoteTorrServerUrl = s.RemoteTorrServerUrl,
        AutoStartTorrServer = s.AutoStartTorrServer,
        TorrServerPort = s.TorrServerPort,
        TorrServerExecutablePath = s.TorrServerExecutablePath,
        UseRamCache = s.UseRamCache,
        RamCacheMb = s.RamCacheMb,
        AutoConfigureLampa = s.AutoConfigureLampa,
        ForceBridgeSettings = s.ForceBridgeSettings,
        ParserEnabled = s.ParserEnabled,
        ParserType = s.ParserType,
        ParserUrl = s.ParserUrl,
        ParserApiKey = s.ParserApiKey,
        PlayerMode = s.PlayerMode,
        CustomPlayerPath = s.CustomPlayerPath,
        FullscreenPlayer = s.FullscreenPlayer,
        PreventSleepDuringPlayback = s.PreventSleepDuringPlayback,
        EnableGamepadNavigation = s.EnableGamepadNavigation,
        MinimizeToTrayOnClose = s.MinimizeToTrayOnClose,
        StartFullscreen = s.StartFullscreen,
        AutoCheckUpdates = s.AutoCheckUpdates
    };
}
