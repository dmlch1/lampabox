using Microsoft.Extensions.Logging;

namespace LampaBox.Core.Services;

public sealed record MirrorCheckResult(string SelectedUrl, bool Switched, string? PreviousUrl);

/// <summary>
/// Checks reachability of Lampa mirrors and torrent parsers on startup, switching automatically if unreachable.
/// </summary>
public sealed class EndpointHealthChecker
{
    public static readonly string[] DefaultLampaMirrors =
    [
        "https://cf.lampa.mx",
        "http://bylampa.online",
        "https://lampa.mx"
    ];

    public static readonly string[] DefaultParserMirrors =
    [
        "https://jr.maxvol.pro"
    ];

    private readonly HttpClient _httpClient;
    private readonly ILogger<EndpointHealthChecker> _logger;

    public EndpointHealthChecker(HttpClient httpClient, ILogger<EndpointHealthChecker> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<bool> IsReachableAsync(string url, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));

            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
            return (int)resp.StatusCode is >= 200 and < 400;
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

    public async Task<MirrorCheckResult> ResolveWorkingLampaMirrorAsync(
        string configuredUrl,
        CancellationToken cancellationToken = default)
    {
        if (await IsReachableAsync(configuredUrl, cancellationToken).ConfigureAwait(false))
        {
            return new MirrorCheckResult(configuredUrl, false, null);
        }

        foreach (var fallback in DefaultLampaMirrors)
        {
            if (fallback.Equals(configuredUrl, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (await IsReachableAsync(fallback, cancellationToken).ConfigureAwait(false))
            {
                _logger.LogInformation("Configured Lampa mirror {Old} unreachable; switched to {New}.", configuredUrl, fallback);
                return new MirrorCheckResult(fallback, true, configuredUrl);
            }
        }

        return new MirrorCheckResult(configuredUrl, false, null);
    }
}
