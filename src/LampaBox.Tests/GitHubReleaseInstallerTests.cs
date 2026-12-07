using System.Runtime.InteropServices;
using System.Text.Json;
using LampaBox.Core.Services;
using Xunit;

namespace LampaBox.Tests;

public sealed class GitHubReleaseInstallerTests
{
    [Fact]
    public void SelectTorrServerAsset_PrefersStandardWindowsAmd64OverGst()
    {
        var assets = new[]
        {
            new GitHubAsset("TorrServer-linux-amd64", "https://example.com/linux", 100),
            new GitHubAsset("TorrServer-gst-windows-amd64.exe", "https://example.com/win-gst.exe", 200),
            new GitHubAsset("TorrServer-windows-amd64.exe", "https://example.com/win.exe", 150),
            new GitHubAsset("TorrServer-windows-arm64.exe", "https://example.com/arm64.exe", 140)
        };

        var amd64 = GitHubReleaseInstaller.SelectTorrServerAsset(assets, Architecture.X64);
        var arm64 = GitHubReleaseInstaller.SelectTorrServerAsset(assets, Architecture.Arm64);

        Assert.NotNull(amd64);
        Assert.Equal("TorrServer-windows-amd64.exe", amd64!.Name);

        Assert.NotNull(arm64);
        Assert.Equal("TorrServer-windows-arm64.exe", arm64!.Name);
    }

    [Fact]
    public void ParseAssets_ExtractsValidAssetsFromGitHubJson()
    {
        const string json = """
        {
          "tag_name": "MatriX.135",
          "assets": [
            { "name": "TorrServer-windows-amd64.exe", "browser_download_url": "https://github.com/YouROK/TorrServer/releases/download/MatriX.135/TorrServer-windows-amd64.exe", "size": 123456 }
          ]
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var parsed = GitHubReleaseInstaller.ParseAssets(doc.RootElement);

        Assert.Single(parsed);
        Assert.Equal("TorrServer-windows-amd64.exe", parsed[0].Name);
        Assert.Equal(123456, parsed[0].Size);
    }
}
