using LampaBox.Core.Bridge;
using LampaBox.Core.Models;
using Xunit;

namespace LampaBox.Tests;

public sealed class LampaBridgeScriptTests
{
    [Fact]
    public void BuildInitializationScript_UsesVirtualHttpsBridgeByDefault()
    {
        var settings = new AppSettings
        {
            TorrServerPort = 8095,
            ParserEnabled = true,
            ParserUrl = "https://jr.maxvol.pro",
            PlayerMode = PlayerMode.ExternalMpv
        };

        var script = LampaBridgeScript.BuildInitializationScript(settings, hasExternalPlayer: true);

        Assert.Contains(LocalWebBridgeProxy.TorrServerVirtualOrigin, script);
        Assert.Contains(LocalWebBridgeProxy.ParserVirtualOrigin, script);
        Assert.Contains("\"forceBridgeSettings\":false", script);
        Assert.Contains("Lampa.Player.playlist", script);
        Assert.Contains("\"interceptPlayer\":true", script);
        Assert.Contains("normalizeStreamUrl", script);
        Assert.Contains("extractPlayUrl", script);
        Assert.Contains("nearEnd", script);
        Assert.Contains("setTimeout(postPlay, 50)", script);
        Assert.Contains("window.chrome.webview.postMessage", script);
        Assert.DoesNotContain("window.__lampaBoxInterceptPlayer = false;", script);
    }

    [Fact]
    public void BuildInitializationScript_UsesDirectUrlsWhenVirtualBridgeDisabled()
    {
        var settings = new AppSettings
        {
            TorrServerPort = 8095,
            ParserEnabled = true,
            ParserUrl = "https://jr.maxvol.pro",
            PlayerMode = PlayerMode.BuiltInWeb
        };

        var script = LampaBridgeScript.BuildInitializationScript(settings, hasExternalPlayer: true, useVirtualBridge: false);

        Assert.Contains("http://127.0.0.1:8095", script);
        Assert.Contains("https://jr.maxvol.pro", script);
        Assert.Contains("\"interceptPlayer\":false", script);
    }
}
