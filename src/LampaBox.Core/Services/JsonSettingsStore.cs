using System.Text.Json;
using System.Text.Json.Serialization;
using LampaBox.Core.Models;
using Microsoft.Extensions.Logging;

namespace LampaBox.Core.Services;

public interface ISettingsStore
{
    AppSettings Load();
    Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default);
}

/// <summary>
/// Atomic JSON settings store for <see cref="AppSettings"/>.
/// </summary>
public sealed class JsonSettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly AppPaths _paths;
    private readonly ILogger<JsonSettingsStore> _logger;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public JsonSettingsStore(AppPaths paths, ILogger<JsonSettingsStore> logger)
    {
        _paths = paths;
        _logger = logger;
    }

    public AppSettings Load()
    {
        _paths.EnsureDirectoriesExist();

        if (!File.Exists(_paths.SettingsFilePath))
        {
            return AppSettings.CreateDefault();
        }

        try
        {
            var json = File.ReadAllText(_paths.SettingsFilePath);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions);
            return Normalize(loaded ?? AppSettings.CreateDefault());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read settings from {Path}; falling back to defaults.", _paths.SettingsFilePath);
            return AppSettings.CreateDefault();
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        _paths.EnsureDirectoriesExist();
        var normalized = Normalize(settings);
        var json = JsonSerializer.Serialize(normalized, SerializerOptions);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var tempPath = _paths.SettingsFilePath + ".tmp";
            await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, _paths.SettingsFilePath, overwrite: true);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static AppSettings Normalize(AppSettings settings)
    {
        var trimmedLampa = settings.LampaUrl?.Trim().TrimEnd('/') ?? string.Empty;
        if (settings.ConfigVersion < 3 &&
            (string.IsNullOrWhiteSpace(trimmedLampa) ||
             trimmedLampa.Equals("https://lampa.mx", StringComparison.OrdinalIgnoreCase) ||
             trimmedLampa.Equals("http://lampa.mx", StringComparison.OrdinalIgnoreCase) ||
             trimmedLampa.Equals("https://bylampa.online", StringComparison.OrdinalIgnoreCase)))
        {
            settings.LampaUrl = AppSettings.DefaultLampaUrl;
        }

        var trimmedParser = settings.ParserUrl?.Trim().TrimEnd('/') ?? string.Empty;
        if (settings.ConfigVersion < 3 &&
            (string.IsNullOrWhiteSpace(trimmedParser) ||
             trimmedParser.Equals("https://jacred.xyz", StringComparison.OrdinalIgnoreCase) ||
             trimmedParser.Equals("http://jacred.xyz", StringComparison.OrdinalIgnoreCase) ||
             trimmedParser.Equals("https://jac.red", StringComparison.OrdinalIgnoreCase)))
        {
            settings.ParserUrl = AppSettings.DefaultParserUrl;
        }

        if (settings.ConfigVersion < 5 && settings.PlayerMode == PlayerMode.ExternalMpv)
        {
            settings.PlayerMode = PlayerMode.EmbeddedMpv;
        }

        settings.ConfigVersion = AppSettings.CurrentConfigVersion;

        if (string.IsNullOrWhiteSpace(settings.LampaUrl) ||
            !Uri.TryCreate(settings.LampaUrl.Trim(), UriKind.Absolute, out var lampaUri) ||
            (lampaUri.Scheme != Uri.UriSchemeHttp && lampaUri.Scheme != Uri.UriSchemeHttps))
        {
            settings.LampaUrl = AppSettings.DefaultLampaUrl;
        }
        else
        {
            settings.LampaUrl = lampaUri.ToString().TrimEnd('/');
        }

        if (string.IsNullOrWhiteSpace(settings.RemoteTorrServerUrl) ||
            !Uri.TryCreate(settings.RemoteTorrServerUrl.Trim(), UriKind.Absolute, out var remoteTsUri) ||
            (remoteTsUri.Scheme != Uri.UriSchemeHttp && remoteTsUri.Scheme != Uri.UriSchemeHttps))
        {
            settings.RemoteTorrServerUrl = "http://192.168.1.50:8090";
        }
        else
        {
            settings.RemoteTorrServerUrl = remoteTsUri.ToString().TrimEnd('/');
        }

        if (settings.TorrServerPort is < 1024 or > 65535)
        {
            settings.TorrServerPort = 8090;
        }

        if (settings.RamCacheMb is < 16 or > 4096)
        {
            settings.RamCacheMb = 128;
        }

        if (string.IsNullOrWhiteSpace(settings.ParserUrl))
        {
            settings.ParserUrl = AppSettings.DefaultParserUrl;
        }
        else
        {
            settings.ParserUrl = settings.ParserUrl.Trim().TrimEnd('/');
        }

        return settings;
    }
}
