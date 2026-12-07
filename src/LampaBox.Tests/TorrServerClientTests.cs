using System.Text.Json;
using LampaBox.Core.Services;
using Xunit;

namespace LampaBox.Tests;

public sealed class TorrServerClientTests
{
    [Fact]
    public void ParseTorrentsStats_AggregatesActiveSpeedAndPeers()
    {
        const string json = """
        [
          { "hash": "aaa", "stat": 3, "download_speed": 5242880, "active_peers": 14 },
          { "hash": "bbb", "stat": 5, "download_speed": 0, "active_peers": 0 },
          { "hash": "ccc", "stat": 3, "download_speed": 1048576, "active_peers": 6 }
        ]
        """;

        using var doc = JsonDocument.Parse(json);
        var stats = TorrServerClient.ParseTorrentsStats(doc.RootElement);

        Assert.Equal(3, stats.TotalCount);
        Assert.Equal(2, stats.ActiveCount);
        Assert.Equal(6291456, stats.DownloadSpeedBytesPerSec);
        Assert.Equal(20, stats.ActivePeers);
    }
}
