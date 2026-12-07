namespace LampaBox.Core.Models;

/// <summary>
/// Playback backend used when launching video streams from Lampa.
/// </summary>
public enum PlayerMode
{
    /// <summary>
    /// Automatically locate and launch mpv (with timeline/resume IPC) or fallback to another detected player.
    /// </summary>
    ExternalMpv = 0,

    /// <summary>
    /// Launch a user-selected external player binary (PotPlayer, MPC-HC/BE, VLC, etc.).
    /// </summary>
    ExternalCustom = 1,

    /// <summary>
    /// Use Lampa's built-in WebView2 HTML5 player without spawning an external process.
    /// </summary>
    BuiltInWeb = 2
}

/// <summary>
/// Persistent application settings stored in JSON.
/// </summary>
public sealed class AppSettings
{
    public const string DefaultLampaUrl = "https://cf.lampa.mx";
    public const string DefaultParserUrl = "https://jr.maxvol.pro";
    public const int CurrentConfigVersion = 3;

    public int ConfigVersion { get; set; }
    public string LampaUrl { get; set; } = DefaultLampaUrl;

    public static AppSettings CreateDefault() => new() { ConfigVersion = CurrentConfigVersion };

    public bool AutoStartTorrServer { get; set; } = true;
    public int TorrServerPort { get; set; } = 8090;
    public string? TorrServerExecutablePath { get; set; }

    public bool UseRamCache { get; set; } = true;
    public int RamCacheMb { get; set; } = 128;

    public bool AutoConfigureLampa { get; set; } = true;
    public bool ParserEnabled { get; set; } = true;
    public string ParserType { get; set; } = "jackett";
    public string ParserUrl { get; set; } = DefaultParserUrl;
    public string? ParserApiKey { get; set; }

    public PlayerMode PlayerMode { get; set; } = PlayerMode.ExternalMpv;
    public string? CustomPlayerPath { get; set; }
    public bool FullscreenPlayer { get; set; } = true;

    public bool MinimizeToTrayOnClose { get; set; } = false;
    public bool StartFullscreen { get; set; } = false;
    public bool AutoCheckUpdates { get; set; } = true;
}

/// <summary>
/// Resolves application data directories under LocalAppData (or a custom root in tests).
/// </summary>
public sealed class AppPaths
{
    public AppPaths(string? rootDirectory = null)
    {
        RootDirectory = string.IsNullOrWhiteSpace(rootDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LampaBox")
            : rootDirectory;
    }

    public string RootDirectory { get; }
    public string BinDirectory => Path.Combine(RootDirectory, "bin");
    public string TorrServerDataDirectory => Path.Combine(RootDirectory, "torrserver-data");
    public string WebView2ProfileDirectory => Path.Combine(RootDirectory, "webview2-profile");
    public string LogsDirectory => Path.Combine(RootDirectory, "logs");
    public string UpdatesDirectory => Path.Combine(RootDirectory, "updates");
    public string SettingsFilePath => Path.Combine(RootDirectory, "settings.json");
    public string DefaultTorrServerExecutablePath => Path.Combine(BinDirectory, GetTorrServerBinaryName());

    public void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(BinDirectory);
        Directory.CreateDirectory(TorrServerDataDirectory);
        Directory.CreateDirectory(WebView2ProfileDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(UpdatesDirectory);
    }

    public static string GetTorrServerBinaryName()
    {
        return System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
            == System.Runtime.InteropServices.Architecture.Arm64
            ? "TorrServer-windows-arm64.exe"
            : "TorrServer-windows-amd64.exe";
    }
}
