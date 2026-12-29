using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using LampaBox.Core.Models;
using Microsoft.Extensions.Logging;

namespace LampaBox.Core.Services;

public sealed record DetectedPlayer(string Name, string ExecutablePath, bool IsMpvCompatible);

public sealed record PlaylistItem(string Url, string Title);

public sealed record PlayMediaRequest(
    string Url,
    string Title,
    double? StartSeconds = null,
    string? TimelineHash = null,
    IReadOnlyList<PlaylistItem>? Playlist = null,
    int PlaylistIndex = 0);

public sealed record PlaybackProgressUpdate(
    string? TimelineHash,
    double TimeSeconds,
    double DurationSeconds,
    bool Ended,
    int? ExitCode = null);

public sealed record MpvTrackInfo(
    int Id,
    string Type,
    string DisplayName,
    bool IsSelected);

/// <summary>
/// Discovers external media players on Windows, builds playlist/IPC arguments, and tracks MPV playback progress.
/// </summary>
public sealed class PlayerLauncher
{
    private readonly AppPaths _paths;
    private readonly ILogger<PlayerLauncher> _logger;
    private readonly object _discoveryLock = new();
    private IReadOnlyList<DetectedPlayer>? _cachedPlayers;
    private DateTime _cacheExpiresUtc;

    public PlayerLauncher(AppPaths paths, ILogger<PlayerLauncher> logger)
    {
        _paths = paths;
        _logger = logger;
    }

    public void InvalidateDiscoveryCache()
    {
        lock (_discoveryLock)
        {
            _cachedPlayers = null;
            _cacheExpiresUtc = DateTime.MinValue;
        }
    }

    public event EventHandler<PlaybackProgressUpdate>? ProgressUpdated;

    public static bool TryValidateStreamUrl(string? rawUrl, out Uri? validatedUri)
    {
        validatedUri = null;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return false;
        }

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        validatedUri = uri;
        return true;
    }

    public IReadOnlyList<DetectedPlayer> DiscoverInstalledPlayers(bool forceRefresh = false)
    {
        if (!forceRefresh)
        {
            lock (_discoveryLock)
            {
                if (_cachedPlayers is not null && DateTime.UtcNow < _cacheExpiresUtc)
                {
                    return _cachedPlayers;
                }
            }
        }

        var winGetLinks = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WinGet", "Links");

        var candidates = new (string Name, bool MpvCompatible, string[] FileNames, string[] ExtraDirs)[]
        {
            ("mpv", true, new[] { "mpv.exe" }, new[]
            {
                Path.Combine(_paths.BinDirectory, "mpv"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "mpv"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "apps", "mpv", "current"),
                winGetLinks,
                @"C:\Program Files\mpv",
                @"C:\mpv"
            }),
            ("mpv.net", true, new[] { "mpvnet.exe" }, new[]
            {
                Path.Combine(_paths.BinDirectory, "mpv"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "mpv.net"),
                winGetLinks,
                @"C:\Program Files\mpv.net"
            }),
            ("PotPlayer", false, new[] { "PotPlayerMini64.exe", "PotPlayerMini.exe" }, new[]
            {
                @"C:\Program Files\DAUM\PotPlayer",
                @"C:\Program Files (x86)\DAUM\PotPlayer",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "PotPlayer"),
                @"C:\PotPlayer"
            }),
            ("MPC-HC", false, new[] { "mpc-hc64.exe", "mpc-hc.exe" }, new[]
            {
                @"C:\Program Files\MPC-HC",
                @"C:\Program Files (x86)\MPC-HC",
                @"C:\Program Files (x86)\K-Lite Codec Pack\MPC-HC64"
            }),
            ("MPC-BE", false, new[] { "mpc-be64.exe", "mpc-be.exe" }, new[]
            {
                @"C:\Program Files\MPC-BE x64",
                @"C:\Program Files\MPC-BE"
            }),
            ("VLC", false, new[] { "vlc.exe" }, new[]
            {
                @"C:\Program Files\VideoLAN\VLC",
                @"C:\Program Files (x86)\VideoLAN\VLC"
            })
        };

        var found = new List<DetectedPlayer>();
        var rawPath = string.Join(
            Path.PathSeparator,
            Environment.GetEnvironmentVariable("PATH") ?? string.Empty,
            OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? string.Empty : string.Empty);
        var pathDirs = rawPath
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var candidate in candidates)
        {
            var matchedPath = FindFirstExisting(candidate.FileNames, candidate.ExtraDirs.Concat(pathDirs));
            if (matchedPath is not null)
            {
                found.Add(new DetectedPlayer(candidate.Name, matchedPath, candidate.MpvCompatible));
            }
        }

        lock (_discoveryLock)
        {
            _cachedPlayers = found;
            _cacheExpiresUtc = DateTime.UtcNow.AddSeconds(15);
        }

        return found;
    }

    public DetectedPlayer? ResolvePlayer(AppSettings settings)
    {
        if (settings.PlayerMode == PlayerMode.BuiltInWeb)
        {
            return null;
        }

        if (settings.PlayerMode == PlayerMode.ExternalCustom &&
            !string.IsNullOrWhiteSpace(settings.CustomPlayerPath) &&
            File.Exists(settings.CustomPlayerPath))
        {
            var fileName = GetExecutableFileName(settings.CustomPlayerPath);
            var isMpv = fileName.Equals("mpv.exe", StringComparison.OrdinalIgnoreCase) ||
                        fileName.Equals("mpvnet.exe", StringComparison.OrdinalIgnoreCase);
            return new DetectedPlayer(Path.GetFileNameWithoutExtension(fileName), settings.CustomPlayerPath, isMpv);
        }

        if (settings.PlayerMode == PlayerMode.EmbeddedMpv && ResolveEmbeddedMpv(settings) is { } embedded)
        {
            return embedded;
        }

        var installed = DiscoverInstalledPlayers();
        return installed.FirstOrDefault(p => p.IsMpvCompatible) ?? installed.FirstOrDefault();
    }

    public DetectedPlayer? ResolveEmbeddedMpv(AppSettings settings)
    {
        if (settings.PlayerMode != PlayerMode.EmbeddedMpv)
        {
            return null;
        }

        var managedMpv = Path.Combine(_paths.BinDirectory, "mpv", "mpv.exe");
        if (File.Exists(managedMpv))
        {
            return new DetectedPlayer("mpv", managedMpv, true);
        }

        return DiscoverInstalledPlayers()
            .FirstOrDefault(p => GetExecutableFileName(p.ExecutablePath).Equals("mpv.exe", StringComparison.OrdinalIgnoreCase));
    }

    public string? WriteTempPlaylistFile(PlayMediaRequest request, bool startFromSelectedIndex = false) =>
        WriteTempPlaylistFile(request, startFromSelectedIndex, out _);

    public string? WriteTempPlaylistFile(PlayMediaRequest request, bool startFromSelectedIndex, out int adjustedStartIndex)
    {
        adjustedStartIndex = 0;
        if (request.Playlist is not { Count: > 1 })
        {
            return null;
        }

        var startIndex = startFromSelectedIndex && request.PlaylistIndex > 0 && request.PlaylistIndex < request.Playlist.Count
            ? request.PlaylistIndex
            : 0;

        var validEntries = new List<PlaylistItem>();
        for (var i = startIndex; i < request.Playlist.Count; i++)
        {
            var item = request.Playlist[i];
            if (TryValidateStreamUrl(item.Url, out var safeUri) && safeUri is not null)
            {
                if (!startFromSelectedIndex && i == request.PlaylistIndex)
                {
                    adjustedStartIndex = validEntries.Count;
                }
                validEntries.Add(new PlaylistItem(NormalizePlayableUri(safeUri).AbsoluteUri, SanitizeTitle(item.Title)));
            }
        }

        if (validEntries.Count <= 1)
        {
            return null;
        }

        _paths.EnsureDirectoriesExist();
        var m3uPath = Path.Combine(_paths.TempDirectory, "current-playlist.m3u8");
        var sb = new StringBuilder("#EXTM3U\n");
        foreach (var item in validEntries)
        {
            sb.Append("#EXTINF:-1,").Append(item.Title).Append('\n');
            sb.Append(item.Url).Append('\n');
        }

        File.WriteAllText(m3uPath, sb.ToString(), new UTF8Encoding(false));
        return m3uPath;
    }

    public static IReadOnlyList<string> BuildPlayerArguments(
        DetectedPlayer player,
        PlayMediaRequest request,
        Uri safeUrl,
        bool fullscreen,
        string? ipcPipeName,
        string? playlistFilePath = null,
        nint? embedWindowHandle = null,
        bool safeFallbackMode = false)
    {
        var args = new List<string>();
        var safeTitle = SanitizeTitle(request.Title);

        var playableUri = NormalizePlayableUri(safeUrl);

        if (player.IsMpvCompatible)
        {
            var isPlainMpv = GetExecutableFileName(player.ExecutablePath)
                .Equals("mpv.exe", StringComparison.OrdinalIgnoreCase);

            if (embedWindowHandle is { } wid && wid != nint.Zero && isPlainMpv)
            {
                args.Add($"--wid={wid}");
                args.Add("--osc=yes");
                args.Add("--osd-level=1");
                args.Add("--osd-bar=yes");
                args.Add("--osd-font-size=30");
                args.Add("--idle=no");
                args.Add("--keep-open=no");
            }
            else
            {
                if (isPlainMpv)
                {
                    args.Add("--force-window=immediate");
                }
                if (fullscreen)
                {
                    args.Add("--fullscreen");
                }
            }

            args.Add(safeFallbackMode ? "--hwdec=no" : "--hwdec=auto-safe");
            args.Add("--alang=ru,rus,russian,en,eng");
            args.Add("--slang=ru,rus,russian,en,eng");
            args.Add("--audio-pitch-correction=yes");
            if (!safeFallbackMode)
            {
                args.Add("--tone-mapping=bt.2446a");
                args.Add("--tone-mapping-mode=auto");
            }
            // Cap mpv demuxer RAM cache since TorrServer already buffers chunks locally.
            args.Add("--demuxer-max-bytes=64MiB");
            args.Add("--demuxer-max-back-bytes=16MiB");
            // Prevent mpv / mpv.net from dropping back to idle ("Drop a file or URL here")
            // when TorrServer briefly pauses or reconnects on --start seek or repeat opens.
            args.Add("--network-timeout=60");
            if (!safeFallbackMode)
            {
                args.Add("--stream-lavf-o=reconnect=1,reconnect_streamed=1,reconnect_delay_max=5");
            }
            args.Add("--hr-seek=no");
            if (!string.IsNullOrWhiteSpace(safeTitle))
            {
                args.Add($"--force-media-title={safeTitle}");
                args.Add($"--title={safeTitle} — LampaBox");
            }
            if (request.StartSeconds is > 5)
            {
                args.Add($"--start={(int)request.StartSeconds.Value}");
            }
            if (!string.IsNullOrWhiteSpace(ipcPipeName))
            {
                args.Add($@"--input-ipc-server=\\.\pipe\{ipcPipeName}");
            }

            if (isPlainMpv && !safeFallbackMode && !string.IsNullOrWhiteSpace(playlistFilePath))
            {
                args.Add("--load-unsafe-playlists=yes");
                args.Add($"--playlist={playlistFilePath}");
                if (request.PlaylistIndex > 0)
                {
                    args.Add($"--playlist-start={request.PlaylistIndex}");
                }
            }
            else
            {
                // For mpv.net, always pass the direct stream URL so playlist/file parsing never
                // drops back to the empty "Drop a file or URL here" window on repeat opens.
                args.Add(playableUri.AbsoluteUri);
            }

            return args;
        }

        var exeName = GetExecutableFileName(player.ExecutablePath).ToLowerInvariant();
        if (exeName.Contains("potplayer"))
        {
            args.Add(!string.IsNullOrWhiteSpace(playlistFilePath) ? playlistFilePath : playableUri.AbsoluteUri);
            if (request.StartSeconds is > 5)
            {
                var ts = TimeSpan.FromSeconds((int)request.StartSeconds.Value);
                args.Add($"/seek={ts:hh\\:mm\\:ss}");
            }

            return args;
        }

        if (exeName.Contains("vlc"))
        {
            if (fullscreen)
            {
                args.Add("--fullscreen");
            }
            if (!string.IsNullOrWhiteSpace(safeTitle))
            {
                args.Add($"--meta-title={safeTitle}");
            }
            if (request.StartSeconds is > 5)
            {
                args.Add($"--start-time={(int)request.StartSeconds.Value}");
            }
        }
        else if (exeName.Contains("mpc"))
        {
            if (fullscreen)
            {
                args.Add("/fullscreen");
            }
            if (request.StartSeconds is > 5)
            {
                var ts = TimeSpan.FromSeconds((int)request.StartSeconds.Value);
                args.Add("/startpos");
                args.Add(ts.ToString(@"hh\:mm\:ss"));
            }
        }

        args.Add(!string.IsNullOrWhiteSpace(playlistFilePath) ? playlistFilePath : playableUri.AbsoluteUri);
        return args;
    }

    public Task<bool> LaunchAsync(PlayMediaRequest request, AppSettings settings, CancellationToken cancellationToken = default)
    {
        if (!TryValidateStreamUrl(request.Url, out var safeUrl) || safeUrl is null)
        {
            _logger.LogWarning("Rejected unsafe or invalid media URL: {Url}", request.Url);
            return Task.FromResult(false);
        }

        var player = ResolvePlayer(settings);
        if (player is null)
        {
            _logger.LogInformation("No external player resolved for mode {Mode}.", settings.PlayerMode);
            return Task.FromResult(false);
        }

        var playlistFilePath = WriteTempPlaylistFile(
            request,
            startFromSelectedIndex: !player.IsMpvCompatible,
            out var adjustedPlaylistIndex);
        var adjustedRequest = adjustedPlaylistIndex == request.PlaylistIndex
            ? request
            : request with { PlaylistIndex = adjustedPlaylistIndex };
        var pipeName = player.IsMpvCompatible ? $"lampabox-mpv-{Guid.NewGuid():N}" : null;

        var startInfo = new ProcessStartInfo
        {
            FileName = player.ExecutablePath,
            UseShellExecute = false
        };

        var builtArgs = BuildPlayerArguments(player, adjustedRequest, safeUrl, settings.FullscreenPlayer, pipeName, playlistFilePath);
        foreach (var arg in builtArgs)
        {
            startInfo.ArgumentList.Add(arg);
        }

        _logger.LogInformation("Launching external player {Name} ({Path}) with {Count} args.", player.Name, player.ExecutablePath, builtArgs.Count);

        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };

        if (!process.Start())
        {
            process.Dispose();
            return Task.FromResult(false);
        }

        _ = TrackPlaybackAsync(process, pipeName, request.TimelineHash, cancellationToken);
        return Task.FromResult(true);
    }

    public void MonitorMpvProcess(Process process, string? pipeName, string? timelineHash, CancellationToken cancellationToken = default)
    {
        _ = TrackPlaybackAsync(process, pipeName, timelineHash, cancellationToken);
    }

    public static async Task<bool> SendMpvCommandAsync(string pipeName, string commandJson, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(pipeName))
        {
            return false;
        }

        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(500, cancellationToken).ConfigureAwait(false);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync(commandJson.AsMemory(), cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<IReadOnlyList<MpvTrackInfo>> QueryMpvTracksAsync(
        string pipeName,
        string trackType,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(pipeName))
        {
            return [];
        }

        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(500, cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

            await writer.WriteLineAsync("{\"command\":[\"get_property\",\"track-list\"]}".AsMemory(), cancellationToken).ConfigureAwait(false);

            for (var attempt = 0; attempt < 8; attempt++)
            {
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                using var doc = JsonDocument.Parse(line);
                if (!doc.RootElement.TryGetProperty("error", out var err) ||
                    err.GetString() != "success" ||
                    !doc.RootElement.TryGetProperty("data", out var data) ||
                    data.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var result = new List<MpvTrackInfo>();
                foreach (var item in data.EnumerateArray())
                {
                    var type = item.TryGetProperty("type", out var tp) ? tp.GetString() : null;
                    if (!string.Equals(type, trackType, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var id = item.TryGetProperty("id", out var idp) && idp.TryGetInt32(out var idVal) ? idVal : 0;
                    if (id <= 0)
                    {
                        continue;
                    }

                    var title = item.TryGetProperty("title", out var tlp) ? tlp.GetString() : null;
                    var lang = item.TryGetProperty("lang", out var lgp) ? lgp.GetString() : null;
                    var codec = item.TryGetProperty("codec", out var cdp) ? cdp.GetString() : null;
                    var selected = item.TryGetProperty("selected", out var slp) && slp.ValueKind == JsonValueKind.True;

                    var parts = new List<string>();
                    if (!string.IsNullOrWhiteSpace(title)) parts.Add(title.Trim());
                    if (!string.IsNullOrWhiteSpace(lang)) parts.Add(lang.Trim().ToUpperInvariant());
                    if (!string.IsNullOrWhiteSpace(codec)) parts.Add(codec.Trim().ToUpperInvariant());

                    var label = parts.Count > 0 ? string.Join(" • ", parts) : $"Дорожка #{id}";
                    result.Add(new MpvTrackInfo(id, type!, label, selected));
                }

                return result;
            }
        }
        catch
        {
            // Ignore transient IPC read errors
        }

        return [];
    }

    public static async Task<double?> QueryMpvBufferSecondsAsync(
        string pipeName,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(pipeName))
        {
            return null;
        }

        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(300, cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            return await QueryMpvDoubleAsync(writer, reader, "demuxer-cache-duration", cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private async Task TrackPlaybackAsync(
        Process process,
        string? pipeName,
        string? timelineHash,
        CancellationToken cancellationToken)
    {
        using (process)
        {
            double lastTime = 0;
            double lastDuration = 0;

            using var trackerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            var ipcTask = pipeName is not null && OperatingSystem.IsWindows()
                ? PollMpvPipeAsync(pipeName, process, (pos, dur) =>
                {
                    lastTime = pos;
                    lastDuration = dur;
                    ProgressUpdated?.Invoke(this, new PlaybackProgressUpdate(timelineHash, pos, dur, false));
                }, trackerCts.Token)
                : Task.CompletedTask;

            int? exitCode = null;
            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                if (process.HasExited)
                {
                    exitCode = process.ExitCode;
                }
            }
            catch (OperationCanceledException)
            {
                // Ignore app shutdown cancellation
            }
            finally
            {
                trackerCts.Cancel();
                try { await ipcTask.ConfigureAwait(false); } catch { /* ignore */ }
                ProgressUpdated?.Invoke(this, new PlaybackProgressUpdate(timelineHash, lastTime, lastDuration, true, exitCode));
            }
        }
    }

    private async Task PollMpvPipeAsync(
        string pipeName,
        Process process,
        Action<double, double> onProgress,
        CancellationToken ct)
    {
        for (var i = 0; i < 20 && !ct.IsCancellationRequested && !process.HasExited; i++)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(300, ct).ConfigureAwait(false);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                double lastReportedPos = -10;
                while (!ct.IsCancellationRequested && !process.HasExited && pipe.IsConnected)
                {
                    var pos = await QueryMpvDoubleAsync(writer, reader, "time-pos", ct).ConfigureAwait(false);
                    var dur = await QueryMpvDoubleAsync(writer, reader, "duration", ct).ConfigureAwait(false);
                    if (pos is > 0 && dur is > 0 && Math.Abs(pos.Value - lastReportedPos) >= 3.0)
                    {
                        lastReportedPos = pos.Value;
                        onProgress(pos.Value, dur.Value);
                    }

                    await Task.Delay(2500, ct).ConfigureAwait(false);
                }

                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task<double?> QueryMpvDoubleAsync(
        StreamWriter writer,
        StreamReader reader,
        string property,
        CancellationToken ct)
    {
        var cmd = $"{{\"command\":[\"get_property\",\"{property}\"]}}";
        await writer.WriteLineAsync(cmd.AsMemory(), ct).ConfigureAwait(false);

        for (var attempts = 0; attempts < 5; attempts++)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                return null;
            }

            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("error", out var err) &&
                    err.GetString() == "success" &&
                    doc.RootElement.TryGetProperty("data", out var data) &&
                    data.ValueKind == JsonValueKind.Number)
                {
                    return data.GetDouble();
                }
            }
            catch
            {
                // Ignore event lines and continue reading response
            }
        }

        return null;
    }

    private static string? FindFirstExisting(IEnumerable<string> fileNames, IEnumerable<string> directories)
    {
        foreach (var dir in directories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                continue;
            }

            foreach (var file in fileNames)
            {
                var full = Path.Combine(dir, file);
                if (File.Exists(full))
                {
                    return full;
                }
            }
        }

        return null;
    }

    internal static Uri NormalizePlayableUri(Uri uri)
    {
        if (!uri.AbsolutePath.Contains("/stream/", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(uri.Query))
        {
            return uri;
        }

        var query = uri.Query;
        var updated = System.Text.RegularExpressions.Regex.Replace(
            query,
            @"([?&])(preload|stat)(?==|&|$)[^&]*",
            "$1play",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        if (string.Equals(updated, query, StringComparison.Ordinal))
        {
            return uri;
        }

        var candidate = uri.GetLeftPart(UriPartial.Path) + updated + uri.Fragment;
        return Uri.TryCreate(candidate, UriKind.Absolute, out var normalized)
            ? normalized
            : uri;
    }

    private static string GetExecutableFileName(string path)
    {
        var idx = path.LastIndexOfAny(['\\', '/']);
        return idx >= 0 ? path[(idx + 1)..] : path;
    }

    private static string SanitizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return "LampaBox";
        }

        var cleaned = new string(title.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return cleaned.Length > 140 ? cleaned[..140] : cleaned;
    }
}
