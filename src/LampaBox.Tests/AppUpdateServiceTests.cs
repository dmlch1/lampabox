using System.Text.Json;
using LampaBox.Core.Services;
using Xunit;

namespace LampaBox.Tests;

public sealed class AppUpdateServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"lampabox-upd-{Guid.NewGuid():N}");

    [Theory]
    [InlineData("v1.0.5", 1, 0, 5, 0)]
    [InlineData("1.0.12", 1, 0, 12, 0)]
    [InlineData("v2.1.3-beta", 2, 1, 3, 0)]
    public void TryParseTagVersion_ParsesAndNormalizesTags(string tag, int major, int minor, int build, int rev)
    {
        var ok = AppUpdateService.TryParseTagVersion(tag, out var parsed);
        Assert.True(ok);
        Assert.Equal(new Version(major, minor, build, rev), parsed);
    }

    [Fact]
    public void ParseUpdateFromReleaseJson_ReturnsNullWhenVersionsMatch()
    {
        const string json = """
        {
          "tag_name": "v1.0.5",
          "html_url": "https://github.com/dmlch1/lampabox/releases/tag/v1.0.5",
          "assets": [
            { "name": "LampaBox.exe", "browser_download_url": "https://example.com/LampaBox.exe", "size": 70000000 }
          ]
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var result = AppUpdateService.ParseUpdateFromReleaseJson(doc.RootElement, new Version(1, 0, 5, 0));

        Assert.Null(result);
    }

    [Fact]
    public void ParseUpdateFromReleaseJson_ReturnsUpdateWhenRemoteIsNewer()
    {
        const string json = """
        {
          "tag_name": "v1.0.6",
          "html_url": "https://github.com/dmlch1/lampabox/releases/tag/v1.0.6",
          "assets": [
            { "name": "LampaBox.exe", "browser_download_url": "https://example.com/LampaBox.exe", "size": 70000000 }
          ]
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var result = AppUpdateService.ParseUpdateFromReleaseJson(doc.RootElement, new Version(1, 0, 5, 0));

        Assert.NotNull(result);
        Assert.Equal("v1.0.6", result!.TagName);
        Assert.Equal(new Version(1, 0, 6, 0), result.Version);
        Assert.Equal(70000000, result.AssetSize);
    }

    [Fact]
    public void HasValidPeHeader_ValidatesMzMagicAndMinimumSize()
    {
        Directory.CreateDirectory(_tempDir);
        var badPath = Path.Combine(_tempDir, "bad.exe");
        File.WriteAllText(badPath, "<html>not an exe</html>");
        Assert.False(AppUpdateService.HasValidPeHeader(badPath));

        var goodPath = Path.Combine(_tempDir, "good.exe");
        var bytes = new byte[2048];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        File.WriteAllBytes(goodPath, bytes);
        Assert.True(AppUpdateService.HasValidPeHeader(goodPath));
    }

    [Fact]
    public void BuildApplyUpdateScript_EscapesSingleQuotesAndRelaunchFlag()
    {
        var script = AppUpdateService.BuildApplyUpdateScript(
            4242,
            @"C:\Users\O'Brien\AppData\Local\LampaBox\updates\LampaBox-1.0.6.exe",
            @"C:\Users\O'Brien\Desktop\LampaBox.exe",
            relaunch: true);

        Assert.Contains("$pidToWait = 4242", script);
        Assert.Contains(@"C:\Users\O''Brien\Desktop\LampaBox.exe", script);
        Assert.Contains("$relaunch = $true", script);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
