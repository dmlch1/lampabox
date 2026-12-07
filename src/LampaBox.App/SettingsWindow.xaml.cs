using System.Windows;
using System.Windows.Controls;
using LampaBox.App.Native;
using LampaBox.Core.Models;
using LampaBox.Core.Services;

namespace LampaBox.App;

public partial class SettingsWindow : Window
{
    private readonly GitHubReleaseInstaller _installer;
    private readonly AppUpdateService _updateService;
    private readonly IReadOnlyList<DetectedPlayer> _detectedPlayers;

    public SettingsWindow(
        AppSettings current,
        IReadOnlyList<DetectedPlayer> detectedPlayers,
        GitHubReleaseInstaller installer,
        AppUpdateService updateService)
    {
        InitializeComponent();
        WindowDwm.ApplyDarkTitleBar(this);

        _detectedPlayers = detectedPlayers;
        _installer = installer;
        _updateService = updateService;

        UpdatedSettings = Clone(current);
        PopulateFields(UpdatedSettings);
    }

    public AppSettings UpdatedSettings { get; private set; }

    private void PopulateFields(AppSettings s)
    {
        LampaUrlBox.Text = s.LampaUrl;
        AutoConfigureLampaCheck.IsChecked = s.AutoConfigureLampa;
        AutoCheckUpdatesCheck.IsChecked = s.AutoCheckUpdates;
        StartFullscreenCheck.IsChecked = s.StartFullscreen;
        MinimizeToTrayCheck.IsChecked = s.MinimizeToTrayOnClose;
        AppVersionText.Text = $"Текущая версия: v{AppUpdateService.GetCurrentAppVersion().ToString(3)}";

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
            PlayerMode.ExternalMpv => 0,
            PlayerMode.ExternalCustom => 1,
            PlayerMode.BuiltInWeb => 2,
            _ => 0
        };

        CustomPlayerPathBox.Text = s.CustomPlayerPath ?? string.Empty;
        FullscreenPlayerCheck.IsChecked = s.FullscreenPlayer;

        DetectedPlayersText.Text = _detectedPlayers.Count > 0
            ? "Найдены плееры на ПК: " + string.Join(", ", _detectedPlayers.Select(p => p.Name))
            : "Внешние плееры (MPV / PotPlayer / MPC-HC / VLC) не найдены — будет использован веб-плеер, либо установите MPV.";

        UpdateCustomPathEnabledState();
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
                System.Windows.Application.Current.Shutdown();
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

        CustomPlayerPathBox.IsEnabled = PlayerModeCombo.SelectedIndex == 1;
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
            PlayerModeCombo.SelectedIndex = 1;
        }
    }

    private async void DownloadPlayer_Click(object sender, RoutedEventArgs e)
    {
        DownloadPlayerBtn.IsEnabled = false;
        DownloadPlayerBtn.Content = "Загрузка...";
        try
        {
            var path = await _installer.InstallLatestMpvNetAsync();
            DetectedPlayersText.Text = "Плеер установлен: " + path;
            System.Windows.MessageBox.Show(
                $"Плеер mpv.net успешно установлен:\n{path}",
                "LampaBox",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"Ошибка скачивания mpv.net:\n{ex.Message}",
                "LampaBox",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            DownloadPlayerBtn.Content = "Скачать mpv.net";
            DownloadPlayerBtn.IsEnabled = true;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TorrServerPortBox.Text.Trim(), out var port) || port is < 1024 or > 65535)
        {
            System.Windows.MessageBox.Show("Укажите корректный порт TorrServer (1024–65535).", "Проверка", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(RamCacheMbBox.Text.Trim(), out var cacheMb) || cacheMb is < 16 or > 4096)
        {
            System.Windows.MessageBox.Show("Размер кэша должен быть от 16 до 4096 МБ.", "Проверка", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var mode = PlayerModeCombo.SelectedIndex switch
        {
            1 => PlayerMode.ExternalCustom,
            2 => PlayerMode.BuiltInWeb,
            _ => PlayerMode.ExternalMpv
        };

        UpdatedSettings = new AppSettings
        {
            ConfigVersion = AppSettings.CurrentConfigVersion,
            LampaUrl = string.IsNullOrWhiteSpace(LampaUrlBox.Text) ? AppSettings.DefaultLampaUrl : LampaUrlBox.Text.Trim(),
            AutoConfigureLampa = AutoConfigureLampaCheck.IsChecked == true,
            AutoCheckUpdates = AutoCheckUpdatesCheck.IsChecked == true,
            StartFullscreen = StartFullscreenCheck.IsChecked == true,
            MinimizeToTrayOnClose = MinimizeToTrayCheck.IsChecked == true,
            AutoStartTorrServer = AutoStartTorrServerCheck.IsChecked == true,
            TorrServerPort = port,
            RamCacheMb = cacheMb,
            UseRamCache = UseRamCacheCheck.IsChecked == true,
            TorrServerExecutablePath = string.IsNullOrWhiteSpace(TorrServerPathBox.Text) ? null : TorrServerPathBox.Text.Trim(),
            ParserEnabled = ParserEnabledCheck.IsChecked == true,
            ParserType = "jackett",
            ParserUrl = string.IsNullOrWhiteSpace(ParserUrlBox.Text) ? AppSettings.DefaultParserUrl : ParserUrlBox.Text.Trim(),
            ParserApiKey = string.IsNullOrWhiteSpace(ParserApiKeyBox.Text) ? null : ParserApiKeyBox.Text.Trim(),
            PlayerMode = mode,
            CustomPlayerPath = string.IsNullOrWhiteSpace(CustomPlayerPathBox.Text) ? null : CustomPlayerPathBox.Text.Trim(),
            FullscreenPlayer = FullscreenPlayerCheck.IsChecked == true
        };

        DialogResult = true;
        Close();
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
        AutoStartTorrServer = s.AutoStartTorrServer,
        TorrServerPort = s.TorrServerPort,
        TorrServerExecutablePath = s.TorrServerExecutablePath,
        UseRamCache = s.UseRamCache,
        RamCacheMb = s.RamCacheMb,
        AutoConfigureLampa = s.AutoConfigureLampa,
        ParserEnabled = s.ParserEnabled,
        ParserType = s.ParserType,
        ParserUrl = s.ParserUrl,
        ParserApiKey = s.ParserApiKey,
        PlayerMode = s.PlayerMode,
        CustomPlayerPath = s.CustomPlayerPath,
        FullscreenPlayer = s.FullscreenPlayer,
        MinimizeToTrayOnClose = s.MinimizeToTrayOnClose,
        StartFullscreen = s.StartFullscreen,
        AutoCheckUpdates = s.AutoCheckUpdates
    };
}
