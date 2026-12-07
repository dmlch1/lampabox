using LampaBox.Core.Bridge;
using LampaBox.Core.Models;
using Xunit;

namespace LampaBox.Tests;

public sealed class LampaBridgeScriptTests
{
    [Fact]
    public void BuildInitializationScript_EmbedsSettingsAndPlayerMode()
    {
        var settings = new AppSettings
        {
            TorrServerPort = 8095,
            ParserEnabled = true,
            ParserUrl = "https://jacred.xyz",
            PlayerMode = PlayerMode.ExternalMpv
        };

        var script = LampaBridgeScript.BuildInitializationScript(settings, hasExternalPlayer: true);

        Assert.Contains("http://127.0.0.1:8095", script);
        Assert.Contains("https://jacred.xyz", script);
        Assert.Contains("\"interceptPlayer\":true", script);
        Assert.Contains("window.chrome.webview.postMessage", script);
    }

    [Fact]
    public void BuildInitializationScript_DisablesInterceptForBuiltInWebPlayer()
    {
        var settings = new AppSettings { PlayerMode = PlayerMode.BuiltInWeb };

        var script = LampaBridgeScript.BuildInitializationScript(settings, hasExternalPlayer: true);

        Assert.Contains("\"interceptPlayer\":false", script);
    }
}
