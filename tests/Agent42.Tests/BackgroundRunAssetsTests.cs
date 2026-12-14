using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>
/// Guards the frontend half of single-agent background runs (ADR 0165, AC16). The repo has no JS test runner, so these are source-text
/// checks on the served assets; the behaviour is checked in the DevHost Playwright smoke.
/// </summary>
[Collection("StaticAssets")]
public sealed class BackgroundRunAssetsTests(StaticAssetsServerFixture fixture)
{
    // SHELL is all-or-nothing: a module missing from it breaks the offline load.
    [Fact]
    public async Task Shell_ListsTheModule_AndTheCacheWasBumped()
    {
        var sw = await fixture.Client.GetStringAsync("/sw.js");

        Assert.Contains("\"/js/background.js\"", sw, StringComparison.Ordinal);
        Assert.Contains("agent42-shell-v111", sw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Composer_HasTheToggle_WiredFromMain_AndSendHandsOffWhenArmed()
    {
        var index = await fixture.Client.GetStringAsync("/index.html");
        var main = await fixture.Client.GetStringAsync("/js/main.js");
        var send = await fixture.Client.GetStringAsync("/js/send.js");
        var dom = await fixture.Client.GetStringAsync("/js/dom.js");

        Assert.Contains("id=\"bgBtn\"", index, StringComparison.Ordinal);
        Assert.Contains("getElementById(\"bgBtn\")", dom, StringComparison.Ordinal);
        Assert.Contains("wireBackground();", main, StringComparison.Ordinal);
        // The hand-off sits before the streaming path and never fires for a replay (edit, regenerate, re-send after a reconnect).
        Assert.Contains("if (!replay && backgroundArmed())", send, StringComparison.Ordinal);
        Assert.True(
            send.IndexOf("backgroundArmed()", StringComparison.Ordinal) < send.IndexOf("reconnectWatch?.cancel()", StringComparison.Ordinal),
            "The background hand-off must come before the streaming path.");
    }

    [Fact]
    public async Task Module_PostsToTheEndpoint_KeepsThePromptOnRefusal_AndNeverUsesAMsgElement()
    {
        var module = await fixture.Client.GetStringAsync("/js/background.js");

        Assert.Contains("\"/api/chat/background\"", module, StringComparison.Ordinal);
        // Refusals (incognito, attachments, a non-OK answer) return false BEFORE the composer is cleared, so the prompt survives.
        Assert.True(
            module.IndexOf("if (!res.ok)", StringComparison.Ordinal) < module.IndexOf("input.value = \"\"", StringComparison.Ordinal),
            "The composer is cleared only after the server accepted the run.");
        // Rendered .msg elements are 1:1 with history turns; the status row must not be one.
        Assert.DoesNotContain("className = \"msg", module, StringComparison.Ordinal);
        Assert.Contains("className = \"bgrun", module, StringComparison.Ordinal);
    }
}
