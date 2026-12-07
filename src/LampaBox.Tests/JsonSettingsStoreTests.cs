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

        Assert.Equal("https://bylampa.online", settings.LampaUrl);
        Assert.Equal(8090, settings.TorrServerPort);
        Assert.True(settings.AutoStartTorrServer);
        Assert.Equal("https://jacred.xyz", settings.ParserUrl);
    }

    [Fact]
    public void Load_MigratesV1DefaultLampaMxToBylampa()
    {
        var paths = new AppPaths(_tempRoot);
        paths.EnsureDirectoriesExist();
        File.WriteAllText(paths.SettingsFilePath, """{"LampaUrl":"https://lampa.mx"}""");

        var store = new JsonSettingsStore(paths, NullLogger<JsonSettingsStore>.Instance);
        var loaded = store.Load();

        Assert.Equal("https://bylampa.online", loaded.LampaUrl);
        Assert.Equal(AppSettings.CurrentConfigVersion, loaded.ConfigVersion);
    }

    [Fact]
    public async Task Load_PreservesExplicitLampaMxWhenConfigVersionIsCurrent()
    {
        var store = new JsonSettingsStore(new AppPaths(_tempRoot), NullLogger<JsonSettingsStore>.Instance);
        await store.SaveAsync(new AppSettings
        {
            ConfigVersion = AppSettings.CurrentConfigVersion,
            LampaUrl = "https://lampa.mx"
        });

        var loaded = store.Load();

        Assert.Equal("https://lampa.mx", loaded.LampaUrl);
    }

    [Fact]
    public async Task SaveAndLoad_NormalizesInvalidValues()
    {
        var store = new JsonSettingsStore(new AppPaths(_tempRoot), NullLogger<JsonSettingsStore>.Instance);
        var input = new AppSettings
        {
            LampaUrl = "javascript:alert(1)",
            TorrServerPort = 99999,
            RamCacheMb = 1,
            ParserUrl = "  https://jac.red/  ",
            PlayerMode = PlayerMode.BuiltInWeb
        };

        await store.SaveAsync(input);
        var loaded = store.Load();

        Assert.Equal("https://bylampa.online", loaded.LampaUrl);
        Assert.Equal(8090, loaded.TorrServerPort);
        Assert.Equal(128, loaded.RamCacheMb);
        Assert.Equal("https://jac.red", loaded.ParserUrl);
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

        Assert.Equal("https://bylampa.online", loaded.LampaUrl);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
