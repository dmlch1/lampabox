using System.Net.Http.Headers;
using System.Text;
using LampaBox.Core.Models;

namespace LampaBox.Core.Bridge;

public sealed record ProxyResponseData(
    int StatusCode,
    string ReasonPhrase,
    string RawHeaders,
    Stream ContentStream);

/// <summary>
/// Translates virtual HTTPS local bridge URLs (torrserver.lampabox.local, parser.lampabox.local)
/// to local TorrServer or configured torrent parser endpoints, eliminating Mixed Content,
/// Private Network Access, and CORS errors inside WebView2.
/// </summary>
public sealed class LocalWebBridgeProxy
{
    public const string TorrServerVirtualHost = "torrserver.lampabox.local";
    public const string ParserVirtualHost = "parser.lampabox.local";
    public const string TorrServerVirtualOrigin = "https://" + TorrServerVirtualHost;
    public const string ParserVirtualOrigin = "https://" + ParserVirtualHost;

    private readonly HttpClient _httpClient;

    public LocalWebBridgeProxy(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public static bool IsVirtualBridgeUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.Host.Equals(TorrServerVirtualHost, StringComparison.OrdinalIgnoreCase) ||
               uri.Host.Equals(ParserVirtualHost, StringComparison.OrdinalIgnoreCase);
    }

    public static string GetEffectiveTorrServerBaseUrl(AppSettings settings)
    {
        if (settings.TorrServerMode == TorrServerMode.RemoteUrl &&
            Uri.TryCreate(settings.RemoteTorrServerUrl, UriKind.Absolute, out var remoteUri) &&
            (remoteUri.Scheme == Uri.UriSchemeHttp || remoteUri.Scheme == Uri.UriSchemeHttps))
        {
            return remoteUri.ToString().TrimEnd('/');
        }

        return $"http://127.0.0.1:{settings.TorrServerPort}";
    }

    public static string RewriteVirtualStreamUrlForPlayer(string url, AppSettings settings)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url;
        }

        if (uri.Host.Equals(TorrServerVirtualHost, StringComparison.OrdinalIgnoreCase))
        {
            var baseUri = new Uri(GetEffectiveTorrServerBaseUrl(settings));
            var basePath = baseUri.AbsolutePath.TrimEnd('/');
            var builder = new UriBuilder(baseUri)
            {
                Path = basePath + uri.AbsolutePath,
                Query = uri.Query.TrimStart('?')
            };
            return builder.Uri.AbsoluteUri;
        }

        return url;
    }

    public static string RewriteVirtualStreamUrlForPlayer(string url, int torrServerPort) =>
        RewriteVirtualStreamUrlForPlayer(url, new AppSettings { TorrServerPort = torrServerPort });

    public static Uri? ResolveUpstreamUri(string requestUri, AppSettings settings)
    {
        if (!Uri.TryCreate(requestUri, UriKind.Absolute, out var incoming))
        {
            return null;
        }

        if (incoming.Host.Equals(TorrServerVirtualHost, StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(GetEffectiveTorrServerBaseUrl(settings), UriKind.Absolute, out var tsBase))
            {
                return null;
            }

            var basePath = tsBase.AbsolutePath.TrimEnd('/');
            var builder = new UriBuilder(tsBase)
            {
                Path = basePath + incoming.AbsolutePath,
                Query = incoming.Query.TrimStart('?')
            };
            return builder.Uri;
        }

        if (incoming.Host.Equals(ParserVirtualHost, StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(settings.ParserUrl, UriKind.Absolute, out var parserBase))
            {
                return null;
            }

            var basePath = parserBase.AbsolutePath.TrimEnd('/');
            var builder = new UriBuilder(parserBase)
            {
                Path = basePath + incoming.AbsolutePath,
                Query = incoming.Query.TrimStart('?')
            };
            return builder.Uri;
        }

        return null;
    }

    public async Task<ProxyResponseData?> ForwardAsync(
        string method,
        string requestUri,
        IEnumerable<KeyValuePair<string, string>> requestHeaders,
        Stream? requestBody,
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        if (method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
        {
            var optOrigin = FindHeader(requestHeaders, "Origin");
            return new ProxyResponseData(
                204,
                "No Content",
                BuildCorsHeaders("text/plain", optOrigin),
                Stream.Null);
        }

        var upstreamUri = ResolveUpstreamUri(requestUri, settings);
        if (upstreamUri is null)
        {
            return null;
        }

        using var upstreamReq = new HttpRequestMessage(new HttpMethod(method), upstreamUri);

        string? requestOrigin = null;
        string? contentTypeHeader = null;
        foreach (var (name, value) in requestHeaders)
        {
            if (name.Equals("Origin", StringComparison.OrdinalIgnoreCase))
            {
                requestOrigin = value;
                continue;
            }
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Referer", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                contentTypeHeader = value;
                continue;
            }

            upstreamReq.Headers.TryAddWithoutValidation(name, value);
        }

        if (requestBody is not null &&
            !method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
            !method.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
        {
            using var ms = new MemoryStream();
            await requestBody.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
            var bodyBytes = ms.ToArray();
            if (bodyBytes.Length > 0)
            {
                var content = new ByteArrayContent(bodyBytes);
                if (!string.IsNullOrWhiteSpace(contentTypeHeader) &&
                    MediaTypeHeaderValue.TryParse(contentTypeHeader, out var mediaType))
                {
                    content.Headers.ContentType = mediaType;
                }
                else
                {
                    content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                }
                upstreamReq.Content = content;
            }
        }

        var isMediaStream = upstreamUri.AbsolutePath.StartsWith("/stream", StringComparison.OrdinalIgnoreCase);

        using var apiTimeoutCts = isMediaStream
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        apiTimeoutCts?.CancelAfter(TimeSpan.FromSeconds(25));
        var effectiveCt = apiTimeoutCts?.Token ?? cancellationToken;

        var response = await _httpClient
            .SendAsync(upstreamReq, HttpCompletionOption.ResponseHeadersRead, effectiveCt)
            .ConfigureAwait(false);

        try
        {
            var contentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            var contentLength = response.Content.Headers.ContentLength;
            var headersText = BuildResponseHeaders(response, contentType, requestOrigin);

            if (!isMediaStream)
            {
                var initialCapacity = contentLength is > 0 and <= 16 * 1024 * 1024
                    ? (int)contentLength.Value
                    : 4096;
                var ms = new MemoryStream(initialCapacity);
                await response.Content.CopyToAsync(ms, effectiveCt).ConfigureAwait(false);
                ms.Position = 0;
                var statusCode = (int)response.StatusCode;
                var reasonPhrase = response.ReasonPhrase ?? "OK";
                response.Dispose();
                return new ProxyResponseData(
                    statusCode,
                    reasonPhrase,
                    headersText,
                    ms);
            }

            var rawStream = await response.Content.ReadAsStreamAsync(effectiveCt).ConfigureAwait(false);
            var wrappedStream = new ResponseOwningStream(rawStream, response, contentLength);

            return new ProxyResponseData(
                (int)response.StatusCode,
                response.ReasonPhrase ?? "OK",
                headersText,
                wrappedStream);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static string? FindHeader(IEnumerable<KeyValuePair<string, string>> headers, string name)
    {
        foreach (var kv in headers)
        {
            if (kv.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return kv.Value;
            }
        }
        return null;
    }

    private static string SanitizeHeaderValue(string value) =>
        value.Replace("\r", string.Empty).Replace("\n", string.Empty).Trim();

    private static string BuildCorsHeaders(string contentType, string? requestOrigin)
    {
        var safeOrigin = string.IsNullOrWhiteSpace(requestOrigin) ? null : SanitizeHeaderValue(requestOrigin);
        var allowOrigin = safeOrigin is null
            ? "Access-Control-Allow-Origin: *\r\n"
            : $"Access-Control-Allow-Origin: {safeOrigin}\r\nAccess-Control-Allow-Credentials: true\r\nVary: Origin\r\n";

        return allowOrigin +
               "Access-Control-Allow-Methods: GET, POST, PUT, DELETE, HEAD, OPTIONS\r\n" +
               "Access-Control-Allow-Headers: *\r\n" +
               "Access-Control-Expose-Headers: Content-Length, Content-Range, Accept-Ranges, Content-Type\r\n" +
               "Access-Control-Allow-Private-Network: true\r\n" +
               $"Content-Type: {contentType}\r\n";
    }

    private static string BuildResponseHeaders(HttpResponseMessage response, string contentType, string? requestOrigin)
    {
        var sb = new StringBuilder();
        sb.Append(BuildCorsHeaders(contentType, requestOrigin));

        if (response.Content.Headers.ContentLength is { } len)
        {
            sb.Append($"Content-Length: {len}\r\n");
        }

        if (response.Headers.AcceptRanges.Count > 0)
        {
            sb.Append($"Accept-Ranges: {string.Join(", ", response.Headers.AcceptRanges)}\r\n");
        }

        if (response.Content.Headers.ContentRange is not null)
        {
            sb.Append($"Content-Range: {response.Content.Headers.ContentRange}\r\n");
        }

        return sb.ToString();
    }

    private sealed class ResponseOwningStream(Stream inner, HttpResponseMessage owner, long? knownLength) : Stream
    {
        private long _position;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => knownLength ?? 0;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            _position += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            _position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                owner.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
