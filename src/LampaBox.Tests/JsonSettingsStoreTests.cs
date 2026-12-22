using LampaBox.Core.Models;
using LampaBox.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LampaBox.Tests;

public sealed class JsonSettingsStoreTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"lampabox-test-{Guid.NewGuid():N}");

    [Fact]
    public void Load_WhenFileMissing_ReturnsDefaults()
    {
        var store = new JsonSettingsStore(new AppPaths(_tempRoot), NullLogger<JsonSettingsStore>.Instance);

        var settings = store.Load();

        Assert.Equal("https://cf.lampa.mx", settings.LampaUrl);
        Assert.Equal(8090, settings.TorrServerPort);
        Assert.True(settings.AutoStartTorrServer);
        Assert.Equal("https://jr.maxvol.pro", settings.ParserUrl);
    }

    [Fact]
    public void Load_MigratesOlderDefaultLampaAndParserUrlsToV3()
    {
        var paths = new AppPaths(_tempRoot);
        paths.EnsureDirectoriesExist();
        File.WriteAllText(
            paths.SettingsFilePath,
            """{"ConfigVersion":2,"LampaUrl":"https://bylampa.online","ParserUrl":"https://jacred.xyz"}""");

        var store = new JsonSettingsStore(paths, NullLogger<JsonSettingsStore>.Instance);
        var loaded = store.Load();

        Assert.Equal("https://cf.lampa.mx", loaded.LampaUrl);
        Assert.Equal("https://jr.maxvol.pro", loaded.ParserUrl);
        Assert.Equal(AppSettings.CurrentConfigVersion, loaded.ConfigVersion);
    }

    [Fact]
    public void Load_MigratesOldExternalMpvToSingleEmbeddedPlayer()
    {
        var paths = new AppPaths(_tempRoot);
        paths.EnsureDirectoriesExist();
        File.WriteAllText(
            paths.SettingsFilePath,
            """{"ConfigVersion":4,"PlayerMode":"ExternalMpv"}""");

        var store = new JsonSettingsStore(paths, NullLogger<JsonSettingsStore>.Instance);
        var loaded = store.Load();

        Assert.Equal(PlayerMode.EmbeddedMpv, loaded.PlayerMode);
        Assert.Equal(AppSettings.CurrentConfigVersion, loaded.ConfigVersion);
    }

    [Fact]
    public async Task Load_PreservesExplicitMirrorsWhenConfigVersionIsCurrent()
    {
        var store = new JsonSettingsStore(new AppPaths(_tempRoot), NullLogger<JsonSettingsStore>.Instance);
        await store.SaveAsync(new AppSettings
        {
            ConfigVersion = AppSettings.CurrentConfigVersion,
            LampaUrl = "http://bylampa.online",
            ParserUrl = "http://127.0.0.1:9117"
        });

        var loaded = store.Load();

        Assert.Equal("http://bylampa.online", loaded.LampaUrl);
        Assert.Equal("http://127.0.0.1:9117", loaded.ParserUrl);
    }

    [Fact]
    public async Task SaveAndLoad_NormalizesInvalidValues()
    {
        var store = new JsonSettingsStore(new AppPaths(_tempRoot), NullLogger<JsonSettingsStore>.Instance);
        var input = new AppSettings
        {
            ConfigVersion = AppSettings.CurrentConfigVersion,
            LampaUrl = "javascript:alert(1)",
            TorrServerPort = 99999,
            RamCacheMb = 1,
            ParserUrl = "  https://jr.maxvol.pro/  ",
            PlayerMode = PlayerMode.BuiltInWeb
        };

        await store.SaveAsync(input);
        var loaded = store.Load();

        Assert.Equal("https://cf.lampa.mx", loaded.LampaUrl);
        Assert.Equal(8090, loaded.TorrServerPort);
        Assert.Equal(128, loaded.RamCacheMb);
        Assert.Equal("https://jr.maxvol.pro", loaded.ParserUrl);
        Assert.Equal(PlayerMode.BuiltInWeb, loaded.PlayerMode);
    }

    [Fact]
    public void Load_WhenJsonCorrupted_FallsBackToDefaults()
    {
        var paths = new AppPaths(_tempRoot);
        paths.EnsureDirectoriesExist();
        File.WriteAllText(paths.SettingsFilePath, "{ not valid json");

        var store = new JsonSettingsStore(paths, NullLogger<JsonSettingsStore>.Instance);
        var loaded = store.Load();

        Assert.Equal("https://cf.lampa.mx", loaded.LampaUrl);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
