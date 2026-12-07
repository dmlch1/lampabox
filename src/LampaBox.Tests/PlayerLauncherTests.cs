using LampaBox.Core.Services;
using Xunit;

namespace LampaBox.Tests;

public sealed class PlayerLauncherTests
{
    [Theory]
    [InlineData("http://127.0.0.1:8090/stream/video.mkv?link=abc&index=1&play", true)]
    [InlineData("https://example.com/movie.m3u8", true)]
    [InlineData("file:///C:/Windows/System32/cmd.exe", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("cmd.exe & calc.exe", false)]
    [InlineData("", false)]
    public void TryValidateStreamUrl_AllowsOnlyHttpAndHttps(string url, bool expected)
    {
        var ok = PlayerLauncher.TryValidateStreamUrl(url, out var uri);
        Assert.Equal(expected, ok);
        Assert.Equal(expected, uri is not null);
    }

    [Fact]
    public void BuildPlayerArguments_ForMpv_SanitizesTitleAndIncludesIpcAndStartTime()
    {
        var player = new DetectedPlayer("mpv", @"C:\mpv\mpv.exe", true);
        var req = new PlayMediaRequest("http://127.0.0.1:8090/stream/film.mkv", "Dune\r\n--evil", StartSeconds: 125.7);
        var uri = new Uri(req.Url);

        var args = PlayerLauncher.BuildPlayerArguments(player, req, uri, fullscreen: true, ipcPipeName: "test-pipe");

        Assert.Contains("--fullscreen", args);
        Assert.Contains("--force-window=immediate", args);
        Assert.Contains("--hwdec=auto-safe", args);
        Assert.Contains("--start=125", args);
        Assert.Contains(@"--input-ipc-server=\\.\pipe\test-pipe", args);
        Assert.Contains("--force-media-title=Dune--evil", args);
        Assert.Equal(req.Url, args[^1]);
    }

    [Fact]
    public void BuildPlayerArguments_ForMpvNet_OmitsForceWindowSwitch()
    {
        var player = new DetectedPlayer("mpv.net", @"C:\mpv\mpvnet.exe", true);
        var req = new PlayMediaRequest("http://127.0.0.1:8090/stream/film.mkv", "Interstellar");
        var uri = new Uri(req.Url);

        var args = PlayerLauncher.BuildPlayerArguments(player, req, uri, fullscreen: true, ipcPipeName: "net-pipe");

        Assert.DoesNotContain("--force-window=immediate", args);
        Assert.Contains("--fullscreen", args);
        Assert.Contains(@"--input-ipc-server=\\.\pipe\net-pipe", args);
    }

    [Fact]
    public void BuildPlayerArguments_ForMpvNetWithPlaylist_PassesPlaylistPositionally()
    {
        var player = new DetectedPlayer("mpv.net", @"C:\mpv\mpvnet.exe", true);
        var req = new PlayMediaRequest(
            "http://127.0.0.1:8090/stream/ep2.mkv?link=abc&index=2&preload",
            "Episode 2",
            PlaylistIndex: 1);
        var uri = new Uri(req.Url);

        var args = PlayerLauncher.BuildPlayerArguments(
            player,
            req,
            uri,
            fullscreen: false,
            ipcPipeName: "net-pipe",
            playlistFilePath: @"C:\temp\current-playlist.m3u8");

        Assert.Contains(@"C:\temp\current-playlist.m3u8", args);
        Assert.DoesNotContain(@"--playlist=C:\temp\current-playlist.m3u8", args);
        Assert.Contains("--playlist-start=1", args);
    }

    [Fact]
    public void BuildPlayerArguments_RewritesTorrServerPreloadAndStatToPlay()
    {
        var player = new DetectedPlayer("mpv.net", @"C:\mpv\mpvnet.exe", true);
        var req = new PlayMediaRequest(
            "http://127.0.0.1:8090/stream/Dune%202.mkv?link=abc&index=1&preload",
            "Dune 2");
        var uri = new Uri(req.Url);

        var args = PlayerLauncher.BuildPlayerArguments(player, req, uri, fullscreen: false, ipcPipeName: null);

        Assert.Equal("http://127.0.0.1:8090/stream/Dune%202.mkv?link=abc&index=1&play", args[^1]);
    }

    [Fact]
    public void BuildPlayerArguments_WhenEmbeddedWithPlaylist_IncludesWidOscAndPlaylistStart()
    {
        var player = new DetectedPlayer("mpv", @"C:\mpv\mpv.exe", true);
        var req = new PlayMediaRequest(
            "http://127.0.0.1:8090/stream/ep2.mkv",
            "Episode 2",
            PlaylistIndex: 1);
        var uri = new Uri(req.Url);

        var args = PlayerLauncher.BuildPlayerArguments(
            player,
            req,
            uri,
            fullscreen: false,
            ipcPipeName: "embed-pipe",
            playlistFilePath: @"C:\temp\current-playlist.m3u8",
            embedWindowHandle: 123456);

        Assert.Contains("--wid=123456", args);
        Assert.Contains("--osc=yes", args);
        Assert.Contains("--playlist=C:\\temp\\current-playlist.m3u8", args);
        Assert.Contains("--playlist-start=1", args);
        Assert.DoesNotContain("--force-window=immediate", args);
    }

    [Fact]
    public void BuildPlayerArguments_ForVlc_UsesVlcFlags()
    {
        var player = new DetectedPlayer("VLC", @"C:\Program Files\VideoLAN\VLC\vlc.exe", false);
        var req = new PlayMediaRequest("http://127.0.0.1:8090/stream/film.mkv", "Matrix", StartSeconds: 60);
        var uri = new Uri(req.Url);

        var args = PlayerLauncher.BuildPlayerArguments(player, req, uri, fullscreen: true, ipcPipeName: null);

        Assert.Contains("--fullscreen", args);
        Assert.Contains("--start-time=60", args);
        Assert.Contains("--meta-title=Matrix", args);
        Assert.Equal(req.Url, args[^1]);
    }
}
