using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace LampaBox.Core.Services;

public sealed record TorrServerLiveStats(
    int ActiveCount,
    int TotalCount,
    double DownloadSpeedBytesPerSec,
    int ActivePeers);

public interface ITorrServerClient
{
    Task<bool> CheckHealthAsync(int port, CancellationToken cancellationToken = default);
    Task<bool> CheckHealthAsync(string baseUrl, CancellationToken cancellationToken = default);
    Task<bool> ApplyCacheSettingsAsync(int port, bool useRamCache, int cacheMb, CancellationToken cancellationToken = default);
    Task<bool> ApplyCacheSettingsAsync(string baseUrl, bool useRamCache, int cacheMb, CancellationToken cancellationToken = default);
    Task<TorrServerLiveStats> GetStatsAsync(string baseUrl, CancellationToken cancellationToken = default);
    Task<int> ClearAllTorrentsAsync(string baseUrl, CancellationToken cancellationToken = default);
}

/// <summary>
/// Lightweight HTTP client for TorrServer MatriX control and telemetry endpoints.
/// </summary>
public sealed class TorrServerClient : ITorrServerClient
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<TorrServerClient> _logger;

    public TorrServerClient(HttpClient httpClient, ILogger<TorrServerClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public Task<bool> CheckHealthAsync(int port, CancellationToken cancellationToken = default) =>
        CheckHealthAsync($"http://127.0.0.1:{port}", cancellationToken);

    public async Task<bool> CheckHealthAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));

            using var response = await _httpClient
                .GetAsync($"{baseUrl.TrimEnd('/')}/echo", timeoutCts.Token)
                .ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    public Task<bool> ApplyCacheSettingsAsync(int port, bool useRamCache, int cacheMb, CancellationToken cancellationToken = default) =>
        ApplyCacheSettingsAsync($"http://127.0.0.1:{port}", useRamCache, cacheMb, cancellationToken);

    public async Task<bool> ApplyCacheSettingsAsync(string baseUrl, bool useRamCache, int cacheMb, CancellationToken cancellationToken = default)
    {
        var settingsUri = $"{baseUrl.TrimEnd('/')}/settings";
        try
        {
            using var getResponse = await _httpClient
                .PostAsJsonAsync(settingsUri, new { action = "get" }, cancellationToken)
                .ConfigureAwait(false);

            if (!getResponse.IsSuccessStatusCode)
            {
                return false;
            }

            var rawJson = await getResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var node = JsonNode.Parse(rawJson)?.AsObject();
            if (node is null)
            {
                return false;
            }

            node["CacheSize"] = (long)cacheMb * 1024L * 1024L;
            node["UseDisk"] = !useRamCache;

            var payload = new JsonObject
            {
                ["action"] = "set",
                ["sets"] = node
            };

            using var setResponse = await _httpClient
                .PostAsJsonAsync(settingsUri, payload, cancellationToken)
                .ConfigureAwait(false);

            return setResponse.IsSuccessStatusCode;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not update TorrServer cache settings on {Url}.", baseUrl);
            return false;
        }
    }

    public async Task<TorrServerLiveStats> GetStatsAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));

            using var response = await _httpClient
                .PostAsJsonAsync($"{baseUrl.TrimEnd('/')}/torrents", new { action = "list" }, timeoutCts.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return new TorrServerLiveStats(0, 0, 0, 0);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token).ConfigureAwait(false);
            return ParseTorrentsStats(doc.RootElement);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new TorrServerLiveStats(0, 0, 0, 0);
        }
    }

    public async Task<int> ClearAllTorrentsAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        var root = baseUrl.TrimEnd('/');
        var torrentsUrl = $"{root}/torrents";
        try
        {
            using var listResp = await _httpClient
                .PostAsJsonAsync(torrentsUrl, new { action = "list" }, cancellationToken)
                .ConfigureAwait(false);

            if (!listResp.IsSuccessStatusCode)
            {
                return 0;
            }

            await using var stream = await listResp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return 0;
            }

            var removed = 0;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("hash", out var hashProp))
                {
                    continue;
                }

                var hash = hashProp.GetString();
                if (string.IsNullOrWhiteSpace(hash))
                {
                    continue;
                }

                using var remResp = await _httpClient
                    .PostAsJsonAsync(torrentsUrl, new { action = "rem", hash }, cancellationToken)
                    .ConfigureAwait(false);
                if (remResp.IsSuccessStatusCode)
                {
                    removed++;
                }
            }

            return removed;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to clear torrents on {Url}.", baseUrl);
            return 0;
        }
    }

    public static TorrServerLiveStats ParseTorrentsStats(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array)
        {
            return new TorrServerLiveStats(0, 0, 0, 0);
        }

        var total = 0;
        var active = 0;
        double totalSpeed = 0;
        var totalPeers = 0;

        foreach (var item in root.EnumerateArray())
        {
            total++;
            var speed = item.TryGetProperty("download_speed", out var sp) && sp.TryGetDouble(out var sVal) ? sVal : 0;
            var peers = item.TryGetProperty("active_peers", out var ap) && ap.TryGetInt32(out var pVal) ? pVal : 0;
            var stat = item.TryGetProperty("stat", out var st) && st.TryGetInt32(out var stVal) ? stVal : 0;

            if (stat == 3 || speed > 0 || peers > 0)
            {
                active++;
                totalSpeed += Math.Max(0, speed);
                totalPeers += Math.Max(0, peers);
            }
        }

        return new TorrServerLiveStats(active, total, totalSpeed, totalPeers);
    }
}
