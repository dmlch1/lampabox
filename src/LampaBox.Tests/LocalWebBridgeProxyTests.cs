using System.Net;
using System.Text;
using LampaBox.Core.Bridge;
using LampaBox.Core.Models;
using Xunit;

namespace LampaBox.Tests;

public sealed class LocalWebBridgeProxyTests
{
    [Fact]
    public void ResolveUpstreamUri_MapsTorrServerAndParserVirtualHosts()
    {
        var settings = new AppSettings
        {
            TorrServerPort = 8095,
            ParserUrl = "https://jr.maxvol.pro"
        };

        var tsUri = LocalWebBridgeProxy.ResolveUpstreamUri(
            "https://torrserver.lampabox.local/stream/film.mkv?link=abc&index=1",
            settings);
        var parserUri = LocalWebBridgeProxy.ResolveUpstreamUri(
            "https://parser.lampabox.local/api/v2.0/indexers/all/results?Query=Dune",
            settings);

        Assert.Equal("http://127.0.0.1:8095/stream/film.mkv?link=abc&index=1", tsUri?.AbsoluteUri);
        Assert.Equal("https://jr.maxvol.pro/api/v2.0/indexers/all/results?Query=Dune", parserUri?.AbsoluteUri);
    }

    [Fact]
    public void RewriteVirtualStreamUrlForPlayer_RewritesVirtualTorrServerToLocalhost()
    {
        var rewritten = LocalWebBridgeProxy.RewriteVirtualStreamUrlForPlayer(
            "https://torrserver.lampabox.local/stream/movie.mkv?link=xyz&play",
            8090);

        Assert.Equal("http://127.0.0.1:8090/stream/movie.mkv?link=xyz&play", rewritten);
    }

    [Fact]
    public async Task ForwardAsync_ReturnsCorsHeadersAndForwardsBody()
    {
        string? capturedMethod = null;
        string? capturedUri = null;
        string? capturedBody = null;

        var handler = new StubHttpMessageHandler(async req =>
        {
            capturedMethod = req.Method.Method;
            capturedUri = req.RequestUri?.AbsoluteUri;
            capturedBody = req.Content is not null ? await req.Content.ReadAsStringAsync() : null;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var proxy = new LocalWebBridgeProxy(http);
        var settings = new AppSettings { TorrServerPort = 8090 };
        using var reqBody = new MemoryStream(Encoding.UTF8.GetBytes("{\"action\":\"get\"}"));

        var res = await proxy.ForwardAsync(
            "POST",
            "https://torrserver.lampabox.local/settings",
            new[] { new KeyValuePair<string, string>("Content-Type", "application/json") },
            reqBody,
            settings);

        Assert.NotNull(res);
        Assert.Equal("POST", capturedMethod);
        Assert.Equal("http://127.0.0.1:8090/settings", capturedUri);
        Assert.Equal("{\"action\":\"get\"}", capturedBody);
        Assert.Equal(200, res!.StatusCode);
        Assert.Contains("Access-Control-Allow-Origin: *", res.RawHeaders);
        Assert.Contains("Access-Control-Allow-Methods: GET, POST, PUT, DELETE, HEAD, OPTIONS", res.RawHeaders);
        Assert.Contains("Access-Control-Expose-Headers: Content-Length, Content-Range, Accept-Ranges, Content-Type", res.RawHeaders);

        using var reader = new StreamReader(res.ContentStream);
        Assert.Equal("{\"ok\":true}", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task ForwardAsync_WhenOriginPresent_EchoesOriginWithCredentials()
    {
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("MatriX.135", Encoding.UTF8, "text/plain")
        }));

        using var http = new HttpClient(handler);
        var proxy = new LocalWebBridgeProxy(http);

        var res = await proxy.ForwardAsync(
            "GET",
            "https://torrserver.lampabox.local/echo",
            new[] { new KeyValuePair<string, string>("Origin", "https://cf.lampa.mx") },
            null,
            new AppSettings());

        Assert.NotNull(res);
        Assert.Contains("Access-Control-Allow-Origin: https://cf.lampa.mx", res!.RawHeaders);
        Assert.Contains("Access-Control-Allow-Credentials: true", res.RawHeaders);
    }

    [Fact]
    public void ResolveUpstreamUri_UsesRemoteTorrServerUrlWhenConfigured()
    {
        var settings = new AppSettings
        {
            TorrServerMode = TorrServerMode.RemoteUrl,
            RemoteTorrServerUrl = "http://192.168.1.50:8090"
        };

        var uri = LocalWebBridgeProxy.ResolveUpstreamUri("https://torrserver.lampabox.local/torrents", settings);
        var streamUrl = LocalWebBridgeProxy.RewriteVirtualStreamUrlForPlayer(
            "https://torrserver.lampabox.local/stream/ep1.mkv?link=123",
            settings);

        Assert.Equal("http://192.168.1.50:8090/torrents", uri?.AbsoluteUri);
        Assert.Equal("http://192.168.1.50:8090/stream/ep1.mkv?link=123", streamUrl);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fn(request);
    }
}
