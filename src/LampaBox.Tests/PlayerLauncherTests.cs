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
    public void BuildPlayerArguments_ForMpvNetWithPlaylist_PassesDirectPlayableUrlAndReconnectFlags()
    {
        var player = new DetectedPlayer("mpv.net", @"C:\mpv\mpvnet.exe", true);
        var req = new PlayMediaRequest(
            "http://127.0.0.1:8090/stream/ep2.mkv?link=abc&index=2&preload",
            "Episode 2",
            StartSeconds: 120,
            PlaylistIndex: 1);
        var uri = new Uri(req.Url);

        var args = PlayerLauncher.BuildPlayerArguments(
            player,
            req,
            uri,
            fullscreen: false,
            ipcPipeName: "net-pipe",
            playlistFilePath: @"C:\temp\current-playlist.m3u8");

        Assert.Equal("http://127.0.0.1:8090/stream/ep2.mkv?link=abc&index=2&play", args[^1]);
        Assert.DoesNotContain(@"--playlist=C:\temp\current-playlist.m3u8", args);
        Assert.DoesNotContain(@"C:\temp\current-playlist.m3u8", args);
        Assert.Contains("--network-timeout=60", args);
        Assert.Contains("--stream-lavf-o=reconnect=1,reconnect_streamed=1,reconnect_delay_max=5", args);
        Assert.Contains("--hr-seek=no", args);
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
        Assert.Contains("--demuxer-max-bytes=64MiB", args);
        Assert.Contains("--demuxer-max-back-bytes=16MiB", args);
    }

    [Fact]
    public void WriteTempPlaylistFile_NormalizesPreloadUrlsToPlay()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"lampabox-pl-{Guid.NewGuid():N}");
        try
        {
            var launcher = new PlayerLauncher(
                new LampaBox.Core.Models.AppPaths(tempRoot),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PlayerLauncher>.Instance);
            var req = new PlayMediaRequest(
                "http://127.0.0.1:8090/stream/ep1.mkv?link=abc&index=1&preload",
                "Series",
                Playlist:
                [
                    new PlaylistItem("http://127.0.0.1:8090/stream/ep1.mkv?link=abc&index=1&preload", "Ep 1"),
                    new PlaylistItem("http://127.0.0.1:8090/stream/ep2.mkv?link=abc&index=2&preload", "Ep 2")
                ]);

            var m3u = launcher.WriteTempPlaylistFile(req);
            Assert.NotNull(m3u);
            var content = File.ReadAllText(m3u!);
            Assert.Contains("http://127.0.0.1:8090/stream/ep1.mkv?link=abc&index=1&play", content);
            Assert.Contains("http://127.0.0.1:8090/stream/ep2.mkv?link=abc&index=2&play", content);
            Assert.DoesNotContain("&preload", content);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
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
        Assert.Contains("--osd-bar=yes", args);
        Assert.Contains("--idle=no", args);
        Assert.Contains("--alang=ru,rus,russian,en,eng", args);
        Assert.Contains("--slang=ru,rus,russian,en,eng", args);
        Assert.Contains("--load-unsafe-playlists=yes", args);
        Assert.Contains("--playlist=C:\\temp\\current-playlist.m3u8", args);
        Assert.Contains("--playlist-start=1", args);
        Assert.DoesNotContain("--force-window=immediate", args);
    }

    [Fact]
    public void BuildPlayerArguments_WhenEmbeddedSafeFallbackMode_UsesHwdecNoDirectUrlAndSkipsOptionalFilters()
    {
        var player = new DetectedPlayer("mpv", @"C:\mpv\mpv.exe", true);
        var req = new PlayMediaRequest("http://127.0.0.1:8090/stream/film.mkv?link=abc&index=1&preload", "Matrix");
        var uri = new Uri(req.Url);

        var args = PlayerLauncher.BuildPlayerArguments(
            player,
            req,
            uri,
            fullscreen: false,
            ipcPipeName: "embed-pipe",
            playlistFilePath: @"C:\temp\current-playlist.m3u8",
            embedWindowHandle: 123456,
            safeFallbackMode: true);

        Assert.Contains("--hwdec=no", args);
        Assert.DoesNotContain("--tone-mapping=bt.2446a", args);
        Assert.DoesNotContain("--stream-lavf-o=reconnect=1,reconnect_streamed=1,reconnect_delay_max=5", args);
        Assert.DoesNotContain(@"--playlist=C:\temp\current-playlist.m3u8", args);
        Assert.Equal("http://127.0.0.1:8090/stream/film.mkv?link=abc&index=1&play", args[^1]);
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

    [Fact]
    public void BuildPlayerArguments_ForPotPlayer_PassesPlayableUrlFirstAndSeekSwitch()
    {
        var player = new DetectedPlayer("PotPlayer", @"C:\Program Files\DAUM\PotPlayer\PotPlayerMini64.exe", false);
        var req = new PlayMediaRequest("http://127.0.0.1:8090/stream/film.mkv?link=abc&index=1&preload", "Matrix", StartSeconds: 125);
        var uri = new Uri(req.Url);

        var args = PlayerLauncher.BuildPlayerArguments(player, req, uri, fullscreen: true, ipcPipeName: null);

        Assert.Equal("http://127.0.0.1:8090/stream/film.mkv?link=abc&index=1&play", args[0]);
        Assert.Contains("/seek=00:02:05", args);
        Assert.DoesNotContain("--fullscreen", args);
    }

    [Fact]
    public void WriteTempPlaylistFile_WhenStartFromSelectedIndex_SlicesFromEpisodeAndUsesTempDir()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"lampabox-pl-slice-{Guid.NewGuid():N}");
        try
        {
            var paths = new LampaBox.Core.Models.AppPaths(tempRoot);
            var launcher = new PlayerLauncher(
                paths,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PlayerLauncher>.Instance);
            var playlist = new[]
            {
                new PlaylistItem("http://127.0.0.1:8090/stream/ep1.mkv?link=abc&index=1&preload", "Ep 1"),
                new PlaylistItem("http://127.0.0.1:8090/stream/ep2.mkv?link=abc&index=2&preload", "Ep 2"),
                new PlaylistItem("http://127.0.0.1:8090/stream/ep3.mkv?link=abc&index=3&preload", "Ep 3")
            };

            var midReq = new PlayMediaRequest(playlist[1].Url, "Ep 2", Playlist: playlist, PlaylistIndex: 1);
            var m3u = launcher.WriteTempPlaylistFile(midReq, startFromSelectedIndex: true);
            Assert.NotNull(m3u);
            Assert.StartsWith(paths.TempDirectory, m3u!, StringComparison.OrdinalIgnoreCase);
            var content = File.ReadAllText(m3u!);
            Assert.DoesNotContain("ep1.mkv", content);
            Assert.Contains("ep2.mkv?link=abc&index=2&play", content);
            Assert.Contains("ep3.mkv?link=abc&index=3&play", content);

            var lastReq = new PlayMediaRequest(playlist[2].Url, "Ep 3", Playlist: playlist, PlaylistIndex: 2);
            Assert.Null(launcher.WriteTempPlaylistFile(lastReq, startFromSelectedIndex: true));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
