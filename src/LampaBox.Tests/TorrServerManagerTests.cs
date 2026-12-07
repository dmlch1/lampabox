using LampaBox.Core.Models;
using LampaBox.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LampaBox.Tests;

public sealed class TorrServerManagerTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"lampabox-ts-{Guid.NewGuid():N}");

    [Fact]
    public async Task StartAsync_WhenBinaryMissingAndNotRunning_ReturnsMissingBinary()
    {
        var paths = new AppPaths(_tempRoot);
        var client = new StubTorrServerClient(healthy: false);
        await using var manager = new TorrServerManager(paths, client, NullLogger<TorrServerManager>.Instance);

        var state = await manager.StartAsync(new AppSettings { TorrServerPort = 18090 });

        Assert.Equal(TorrServerStatus.MissingBinary, state.Status);
    }

    [Fact]
    public async Task StartAsync_WhenAlreadyRespondingExternally_ReturnsExternalRunning()
    {
        var paths = new AppPaths(_tempRoot);
        var client = new StubTorrServerClient(healthy: true);
        await using var manager = new TorrServerManager(paths, client, NullLogger<TorrServerManager>.Instance);

        var state = await manager.StartAsync(new AppSettings { TorrServerPort = 8090 });

        Assert.Equal(TorrServerStatus.ExternalRunning, state.Status);
    }

    [Fact]
    public async Task StartAsync_WhenRemoteModeAndReachable_ReturnsExternalRunning()
    {
        var paths = new AppPaths(_tempRoot);
        var client = new StubTorrServerClient(healthy: true);
        await using var manager = new TorrServerManager(paths, client, NullLogger<TorrServerManager>.Instance);

        var state = await manager.StartAsync(new AppSettings
        {
            TorrServerMode = TorrServerMode.RemoteUrl,
            RemoteTorrServerUrl = "http://192.168.1.50:8090"
        });

        Assert.Equal(TorrServerStatus.ExternalRunning, state.Status);
        Assert.Contains("192.168.1.50:8090", state.Message);
    }

    [Fact]
    public void BuildArguments_QuotesDataDirectory()
    {
        var args = TorrServerManager.BuildArguments(8090, @"C:\Users\User Name\AppData\Local\LampaBox\torrserver-data");
        Assert.Equal("--port 8090 --path \"C:\\Users\\User Name\\AppData\\Local\\LampaBox\\torrserver-data\"", args);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private sealed class StubTorrServerClient(bool healthy) : ITorrServerClient
    {
        public Task<bool> CheckHealthAsync(int port, CancellationToken cancellationToken = default) =>
            Task.FromResult(healthy);

        public Task<bool> CheckHealthAsync(string baseUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult(healthy);

        public Task<bool> ApplyCacheSettingsAsync(int port, bool useRamCache, int cacheMb, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<bool> ApplyCacheSettingsAsync(string baseUrl, bool useRamCache, int cacheMb, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<TorrServerLiveStats> GetStatsAsync(string baseUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TorrServerLiveStats(0, 0, 0, 0));

        public Task<int> ClearAllTorrentsAsync(string baseUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
    }
}
