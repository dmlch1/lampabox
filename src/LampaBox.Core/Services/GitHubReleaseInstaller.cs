using System.IO.Compression;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using LampaBox.Core.Models;
using Microsoft.Extensions.Logging;

namespace LampaBox.Core.Services;

public sealed record DownloadProgress(long BytesReceived, long? TotalBytes, string Stage)
{
    public double? Percentage => TotalBytes is > 0
        ? Math.Clamp((double)BytesReceived / TotalBytes.Value * 100.0, 0.0, 100.0)
        : null;
}

public sealed record GitHubAsset(string Name, string DownloadUrl, long Size);

/// <summary>
/// Downloads official TorrServer MatriX Windows binaries from YouROK/TorrServer GitHub Releases.
/// </summary>
public sealed class GitHubReleaseInstaller
{
    private const string TorrServerLatestReleaseApi = "https://api.github.com/repos/YouROK/TorrServer/releases/latest";
    private const string MpvNetLatestReleaseApi = "https://api.github.com/repos/mpvnet-player/mpv.net/releases/latest";

    private readonly HttpClient _httpClient;
    private readonly AppPaths _paths;
    private readonly ILogger<GitHubReleaseInstaller> _logger;

    public GitHubReleaseInstaller(HttpClient httpClient, AppPaths paths, ILogger<GitHubReleaseInstaller> logger)
    {
        _httpClient = httpClient;
        _paths = paths;
        _logger = logger;
    }

    public static GitHubAsset? SelectTorrServerAsset(IEnumerable<GitHubAsset> assets, Architecture architecture)
    {
        var list = assets.ToList();
        var archToken = architecture == Architecture.Arm64 ? "windows-arm64.exe" : "windows-amd64.exe";

        return list.FirstOrDefault(a =>
                   a.Name.Equals($"TorrServer-{archToken}", StringComparison.OrdinalIgnoreCase))
               ?? list.FirstOrDefault(a =>
                   a.Name.Contains(archToken, StringComparison.OrdinalIgnoreCase) &&
                   !a.Name.Contains("-gst-", StringComparison.OrdinalIgnoreCase))
               ?? list.FirstOrDefault(a =>
                   a.Name.Contains(archToken, StringComparison.OrdinalIgnoreCase));
    }

    public static GitHubAsset? SelectMpvNetPortableAsset(IEnumerable<GitHubAsset> assets, Architecture architecture)
    {
        var list = assets.ToList();
        var archToken = architecture == Architecture.Arm64 ? "portable-ARM64.zip" : "portable-x64.zip";

        return list.FirstOrDefault(a =>
                   a.Name.Contains(archToken, StringComparison.OrdinalIgnoreCase) &&
                   a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
    }

    public async Task<string> InstallLatestMpvNetAsync(
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        _paths.EnsureDirectoriesExist();
        var mpvDir = Path.Combine(_paths.BinDirectory, "mpv");
        Directory.CreateDirectory(mpvDir);

        progress?.Report(new DownloadProgress(0, null, "Поиск последнего релиза mpv.net..."));

        using var request = new HttpRequestMessage(HttpMethod.Get, MpvNetLatestReleaseApi);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("LampaBox", "1.0"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var jsonStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(jsonStream, cancellationToken: cancellationToken).ConfigureAwait(false);

        var assets = ParseAssets(document.RootElement);
        var asset = SelectMpvNetPortableAsset(assets, RuntimeInformation.ProcessArchitecture)
            ?? throw new InvalidOperationException("В последнем релизе mpv.net не найден portable ZIP-архив для Windows.");

        var tempZipPath = Path.Combine(_paths.BinDirectory, asset.Name + ".download");
        _logger.LogInformation("Downloading {Asset} ({Size} bytes) to {Path}", asset.Name, asset.Size, tempZipPath);

        try
        {
            using var downloadReq = new HttpRequestMessage(HttpMethod.Get, asset.DownloadUrl);
            downloadReq.Headers.UserAgent.Add(new ProductInfoHeaderValue("LampaBox", "1.0"));

            using var downloadResp = await _httpClient
                .SendAsync(downloadReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            downloadResp.EnsureSuccessStatusCode();

            var totalBytes = downloadResp.Content.Headers.ContentLength ?? asset.Size;
            await using (var remoteStream = await downloadResp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var fileStream = File.Create(tempZipPath))
            {
                var buffer = new byte[81920];
                long totalRead = 0;
                int read;
                while ((read = await remoteStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    totalRead += read;
                    progress?.Report(new DownloadProgress(totalRead, totalBytes, $"Скачивание {asset.Name}..."));
                }
            }

            progress?.Report(new DownloadProgress(totalBytes, totalBytes, "Распаковка плеера mpv.net..."));
            var extractStageDir = Path.Combine(_paths.BinDirectory, "mpv_extract_" + Guid.NewGuid().ToString("N"));
            try
            {
                ZipFile.ExtractToDirectory(tempZipPath, extractStageDir, overwriteFiles: true);
                var exeFound = Directory.EnumerateFiles(extractStageDir, "mpvnet.exe", SearchOption.AllDirectories).FirstOrDefault()
                    ?? Directory.EnumerateFiles(extractStageDir, "mpv.exe", SearchOption.AllDirectories).FirstOrDefault()
                    ?? throw new InvalidDataException("В архиве не найден исполняемый файл плеера.");

                var sourceRoot = Path.GetDirectoryName(exeFound)!;
                if (Directory.Exists(mpvDir))
                {
                    Directory.Delete(mpvDir, recursive: true);
                }
                Directory.Move(sourceRoot, mpvDir);

                var installedExe = Path.Combine(mpvDir, Path.GetFileName(exeFound));
                progress?.Report(new DownloadProgress(totalBytes, totalBytes, "Плеер mpv.net установлен"));
                return installedExe;
            }
            finally
            {
                if (Directory.Exists(extractStageDir))
                {
                    try { Directory.Delete(extractStageDir, recursive: true); } catch { /* ignore */ }
                }
            }
        }
        finally
        {
            if (File.Exists(tempZipPath))
            {
                try { File.Delete(tempZipPath); } catch { /* ignore */ }
            }
        }
    }

    public async Task<string> InstallLatestTorrServerAsync(
        string? destinationPath = null,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        _paths.EnsureDirectoriesExist();
        progress?.Report(new DownloadProgress(0, null, "Поиск последнего релиза TorrServer MatriX..."));

        using var request = new HttpRequestMessage(HttpMethod.Get, TorrServerLatestReleaseApi);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("LampaBox", "1.0"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var jsonStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(jsonStream, cancellationToken: cancellationToken).ConfigureAwait(false);

        var assets = ParseAssets(document.RootElement);
        var asset = SelectTorrServerAsset(assets, RuntimeInformation.ProcessArchitecture)
            ?? throw new InvalidOperationException("В последнем релизе TorrServer не найден бинарный файл для Windows.");

        var targetPath = string.IsNullOrWhiteSpace(destinationPath)
            ? Path.Combine(_paths.BinDirectory, asset.Name)
            : destinationPath;

        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        var tempPath = targetPath + ".download";

        _logger.LogInformation("Downloading {Asset} ({Size} bytes) to {Path}", asset.Name, asset.Size, targetPath);

        using var downloadReq = new HttpRequestMessage(HttpMethod.Get, asset.DownloadUrl);
        downloadReq.Headers.UserAgent.Add(new ProductInfoHeaderValue("LampaBox", "1.0"));

        using var downloadResp = await _httpClient
            .SendAsync(downloadReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        downloadResp.EnsureSuccessStatusCode();

        var totalBytes = downloadResp.Content.Headers.ContentLength ?? asset.Size;
        await using (var remoteStream = await downloadResp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        await using (var fileStream = File.Create(tempPath))
        {
            var buffer = new byte[81920];
            long totalRead = 0;
            int read;
            while ((read = await remoteStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                totalRead += read;
                progress?.Report(new DownloadProgress(totalRead, totalBytes, $"Скачивание {asset.Name}..."));
            }
        }

        File.Move(tempPath, targetPath, overwrite: true);
        progress?.Report(new DownloadProgress(totalBytes, totalBytes, "TorrServer установлен"));
        return targetPath;
    }

    public static IReadOnlyList<GitHubAsset> ParseAssets(JsonElement root)
    {
        if (!root.TryGetProperty("assets", out var assetsElement) || assetsElement.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<GitHubAsset>();
        }

        var result = new List<GitHubAsset>();
        foreach (var item in assetsElement.EnumerateArray())
        {
            var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
            var url = item.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
            var size = item.TryGetProperty("size", out var s) && s.TryGetInt64(out var val) ? val : 0;

            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(url))
            {
                result.Add(new GitHubAsset(name, url, size));
            }
        }

        return result;
    }
}
