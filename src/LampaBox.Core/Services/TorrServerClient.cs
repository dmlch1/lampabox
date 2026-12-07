using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace LampaBox.Core.Services;

public interface ITorrServerClient
{
    Task<bool> CheckHealthAsync(int port, CancellationToken cancellationToken = default);
    Task<bool> ApplyCacheSettingsAsync(int port, bool useRamCache, int cacheMb, CancellationToken cancellationToken = default);
}

/// <summary>
/// Lightweight HTTP client for TorrServer MatriX control endpoints.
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

    public async Task<bool> CheckHealthAsync(int port, CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await _httpClient
                .GetAsync($"http://127.0.0.1:{port}/echo", cancellationToken)
                .ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> ApplyCacheSettingsAsync(int port, bool useRamCache, int cacheMb, CancellationToken cancellationToken = default)
    {
        var settingsUri = $"http://127.0.0.1:{port}/settings";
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
            _logger.LogWarning(ex, "Could not update TorrServer cache settings on port {Port}.", port);
            return false;
        }
    }
}
