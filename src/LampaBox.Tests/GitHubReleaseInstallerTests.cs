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
    public void SelectMpvNetPortableAsset_SelectsMatchingArchitectureZip()
    {
        var assets = new[]
        {
            new GitHubAsset("mpv.net-v7.1.2.0-setup-x64.exe", "https://example.com/setup.exe", 38000000),
            new GitHubAsset("mpv.net-v7.1.2.0-portable-x64.zip", "https://example.com/x64.zip", 114000000),
            new GitHubAsset("mpv.net-v7.1.2.0-portable-ARM64.zip", "https://example.com/arm64.zip", 104000000)
        };

        var x64 = GitHubReleaseInstaller.SelectMpvNetPortableAsset(assets, Architecture.X64);
        var arm64 = GitHubReleaseInstaller.SelectMpvNetPortableAsset(assets, Architecture.Arm64);

        Assert.Equal("mpv.net-v7.1.2.0-portable-x64.zip", x64?.Name);
        Assert.Equal("mpv.net-v7.1.2.0-portable-ARM64.zip", arm64?.Name);
    }

    [Fact]
    public void SelectMpvSevenZipAsset_PrefersStandardCpuBuildOverV3AndDev()
    {
        var assets = new[]
        {
            new GitHubAsset("mpv-dev-x86_64-20261207-git-abc.7z", "https://example.com/dev.7z", 32000000),
            new GitHubAsset("mpv-x86_64-v3-20261207-git-abc.7z", "https://example.com/v3.7z", 29000000),
            new GitHubAsset("mpv-x86_64-20261207-git-abc.7z", "https://example.com/x64.7z", 27000000),
            new GitHubAsset("mpv-aarch64-20261207-git-abc.7z", "https://example.com/arm64.7z", 27000000)
        };

        var x64 = GitHubReleaseInstaller.SelectMpvSevenZipAsset(assets, Architecture.X64);
        var arm64 = GitHubReleaseInstaller.SelectMpvSevenZipAsset(assets, Architecture.Arm64);

        Assert.Equal("mpv-x86_64-20261207-git-abc.7z", x64?.Name);
        Assert.Equal("mpv-aarch64-20261207-git-abc.7z", arm64?.Name);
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
