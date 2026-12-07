using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using LampaBox.Core.Models;
using Microsoft.Extensions.Logging;

namespace LampaBox.Core.Services;

public sealed record AppUpdateInfo(
    Version Version,
    string TagName,
    string DownloadUrl,
    long AssetSize,
    string HtmlUrl);

/// <summary>
/// Checks GitHub Releases for newer LampaBox builds, downloads verified binaries,
/// and applies self-updates safely after process exit on Windows.
/// </summary>
public sealed class AppUpdateService
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/dmlch1/lampabox/releases/latest";

    private readonly HttpClient _httpClient;
    private readonly AppPaths _paths;
    private readonly ILogger<AppUpdateService> _logger;

    public AppUpdateService(HttpClient httpClient, AppPaths paths, ILogger<AppUpdateService> logger)
    {
        _httpClient = httpClient;
        _paths = paths;
        _logger = logger;
    }

    public static Version GetCurrentAppVersion()
    {
        var raw = Assembly.GetEntryAssembly()?.GetName().Version
                  ?? Assembly.GetExecutingAssembly().GetName().Version
                  ?? new Version(1, 0, 0, 0);
        return NormalizeVersion(raw);
    }

    public static Version NormalizeVersion(Version v)
    {
        return new Version(
            Math.Max(0, v.Major),
            Math.Max(0, v.Minor),
            Math.Max(0, v.Build),
            Math.Max(0, v.Revision));
    }

    public static bool TryParseTagVersion(string? tagName, out Version? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(tagName))
        {
            return false;
        }

        var trimmed = tagName.Trim();
        if (trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[1..];
        }

        var dashIndex = trimmed.IndexOf('-');
        if (dashIndex > 0)
        {
            trimmed = trimmed[..dashIndex];
        }

        if (!Version.TryParse(trimmed, out var parsed))
        {
            return false;
        }

        version = NormalizeVersion(parsed);
        return true;
    }

    public static AppUpdateInfo? ParseUpdateFromReleaseJson(JsonElement root, Version currentVersion)
    {
        var tagName = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() : null;
        var htmlUrl = root.TryGetProperty("html_url", out var htmlProp) ? htmlProp.GetString() : null;

        if (!TryParseTagVersion(tagName, out var remoteVersion) || remoteVersion is null)
        {
            return null;
        }

        if (remoteVersion <= NormalizeVersion(currentVersion))
        {
            return null;
        }

        var assets = GitHubReleaseInstaller.ParseAssets(root);
        var exeAsset = assets.FirstOrDefault(a =>
            a.Name.Equals("LampaBox.exe", StringComparison.OrdinalIgnoreCase));

        if (exeAsset is null)
        {
            return null;
        }

        return new AppUpdateInfo(
            remoteVersion,
            tagName!,
            exeAsset.DownloadUrl,
            exeAsset.Size,
            htmlUrl ?? "https://github.com/dmlch1/lampabox/releases/latest");
    }

    public async Task<AppUpdateInfo?> CheckForUpdateAsync(
        Version? currentVersion = null,
        CancellationToken cancellationToken = default)
    {
        var current = currentVersion ?? GetCurrentAppVersion();

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("LampaBox", current.ToString(3)));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var response = await _httpClient.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token).ConfigureAwait(false);

            return ParseUpdateFromReleaseJson(doc.RootElement, current);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Update check skipped or failed.");
            return null;
        }
    }

    public async Task<string> DownloadUpdateAsync(
        AppUpdateInfo update,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        _paths.EnsureDirectoriesExist();

        var stagedPath = Path.Combine(_paths.UpdatesDirectory, $"LampaBox-{update.Version.ToString(3)}.exe");
        if (File.Exists(stagedPath) && HasValidPeHeader(stagedPath) &&
            (update.AssetSize <= 0 || new FileInfo(stagedPath).Length == update.AssetSize))
        {
            return stagedPath;
        }

        var partPath = stagedPath + ".part";
        CleanupOtherFiles(_paths.UpdatesDirectory, keepFileName: Path.GetFileName(stagedPath));

        using var request = new HttpRequestMessage(HttpMethod.Get, update.DownloadUrl);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("LampaBox", "1.0"));

        using var response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var totalBytes = response.Content.Headers.ContentLength ?? update.AssetSize;
        await using (var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        await using (var fileStream = File.Create(partPath))
        {
            var buffer = new byte[81920];
            long received = 0;
            int read;
            while ((read = await remoteStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                received += read;
                progress?.Report(new DownloadProgress(received, totalBytes, $"Скачивание LampaBox {update.TagName}..."));
            }
        }

        if (!HasValidPeHeader(partPath))
        {
            File.Delete(partPath);
            throw new InvalidDataException("Скачанный файл обновления не является корректным Windows-приложением.");
        }

        if (update.AssetSize > 0 && new FileInfo(partPath).Length != update.AssetSize)
        {
            File.Delete(partPath);
            throw new InvalidDataException("Размер скачанного обновления не совпадает с релизом на GitHub.");
        }

        File.Move(partPath, stagedPath, overwrite: true);
        return stagedPath;
    }

    public static bool HasValidPeHeader(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return false;
        }

        var info = new FileInfo(filePath);
        if (info.Length < 1024)
        {
            return false;
        }

        Span<byte> magic = stackalloc byte[2];
        using var fs = File.OpenRead(filePath);
        return fs.Read(magic) == 2 && magic[0] == (byte)'M' && magic[1] == (byte)'Z';
    }

    public static string BuildApplyUpdateScript(int currentPid, string stagedExePath, string targetExePath, bool relaunch)
    {
        static string EscapePsSingleQuoted(string value) => value.Replace("'", "''");

        var staged = EscapePsSingleQuoted(stagedExePath);
        var target = EscapePsSingleQuoted(targetExePath);
        var relaunchLiteral = relaunch ? "$true" : "$false";

        return $$"""
        $ErrorActionPreference = 'SilentlyContinue'
        $pidToWait = {{currentPid}}
        $staged = '{{staged}}'
        $target = '{{target}}'
        $relaunch = {{relaunchLiteral}}

        try {
            Wait-Process -Id $pidToWait -Timeout 20 -ErrorAction SilentlyContinue
        } catch {}

        Start-Sleep -Milliseconds 350

        for ($i = 0; $i -lt 20; $i++) {
            try {
                if (Test-Path -LiteralPath $staged) {
                    Copy-Item -LiteralPath $staged -Destination $target -Force -ErrorAction Stop
                    Remove-Item -LiteralPath $staged -Force -ErrorAction SilentlyContinue
                    break
                }
            } catch {
                Start-Sleep -Milliseconds 400
            }
        }

        if ($relaunch -and (Test-Path -LiteralPath $target)) {
            Start-Process -FilePath $target
        }
        """;
    }

    public bool TryScheduleSelfUpdate(string stagedExePath, bool relaunch)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var targetExePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(targetExePath) ||
            !Path.GetFileName(targetExePath).EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(targetExePath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("Skipping self-update swap when running under host {Path}.", targetExePath);
            return false;
        }

        if (!File.Exists(stagedExePath) || !HasValidPeHeader(stagedExePath))
        {
            return false;
        }

        try
        {
            _paths.EnsureDirectoriesExist();
            var scriptPath = Path.Combine(_paths.UpdatesDirectory, "apply-update.ps1");
            var scriptContent = BuildApplyUpdateScript(Environment.ProcessId, stagedExePath, targetExePath, relaunch);
            File.WriteAllText(scriptPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            if (!CanWriteToDirectory(Path.GetDirectoryName(targetExePath)!))
            {
                startInfo.Verb = "runas";
            }

            startInfo.Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"";
            Process.Start(startInfo);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to schedule self-update.");
            return false;
        }
    }

    public void CleanupAppliedUpdates()
    {
        try
        {
            if (!Directory.Exists(_paths.UpdatesDirectory))
            {
                return;
            }

            var current = GetCurrentAppVersion();
            foreach (var file in Directory.EnumerateFiles(_paths.UpdatesDirectory, "*.exe"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (name.StartsWith("LampaBox-", StringComparison.OrdinalIgnoreCase) &&
                    TryParseTagVersion(name["LampaBox-".Length..], out var stagedVer) &&
                    stagedVer is not null &&
                    stagedVer <= current)
                {
                    File.Delete(file);
                }
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    private static bool CanWriteToDirectory(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, $".lampabox-write-check-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "1");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void CleanupOtherFiles(string directory, string keepFileName)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if (!Path.GetFileName(file).Equals(keepFileName, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(file);
                }
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }
}
