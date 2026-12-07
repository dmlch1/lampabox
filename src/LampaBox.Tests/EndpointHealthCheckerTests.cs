using System.Net;
using LampaBox.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LampaBox.Tests;

public sealed class EndpointHealthCheckerTests
{
    [Fact]
    public async Task ResolveWorkingLampaMirrorAsync_SwitchesWhenPrimaryUnreachable()
    {
        var handler = new StubHandler(req =>
        {
            var host = req.RequestUri?.Host ?? string.Empty;
            if (host == "dead.example.com")
            {
                throw new HttpRequestException("Connection refused");
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var http = new HttpClient(handler);
        var checker = new EndpointHealthChecker(http, NullLogger<EndpointHealthChecker>.Instance);

        var result = await checker.ResolveWorkingLampaMirrorAsync("https://dead.example.com");

        Assert.True(result.Switched);
        Assert.Equal("https://cf.lampa.mx", result.SelectedUrl);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(fn(request));
    }
}
