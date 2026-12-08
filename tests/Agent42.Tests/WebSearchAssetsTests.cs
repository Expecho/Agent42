namespace Agent42.Tests;

/// <summary>
/// Guards the frontend half of the per-user web-search settings (ADR 0157). The repo has no JS test runner, so these assert on
/// the source of the real <c>wwwroot</c> and prove the wiring exists: the module is listed in the all-or-nothing SHELL, reachable
/// from <c>main.js</c> (a module nothing imports is invisible to every other guard), the tab is appended after Chat apps (MCP
/// stays index 3), and the key field is write-only.
/// </summary>
[Collection("StaticAssets")]
public sealed class WebSearchAssetsTests(StaticAssetsServerFixture fixture)
{
    [Fact]
    public async Task ServiceWorker_ListsTheWebSearchModule()
    {
        Assert.Contains("\"/js/websearch.js\"", await fixture.Client.GetStringAsync("/sw.js"));
    }

    [Fact]
    public async Task TheModule_IsReachableFromMainAndProfile()
    {
        var main = await fixture.Client.GetStringAsync("/js/main.js");
        var profile = await fixture.Client.GetStringAsync("/js/profile.js");

        Assert.Contains("from \"./websearch.js\"", main);
        Assert.Contains("wireWebSearch();", main);
        Assert.Contains("loadWebSearch();", profile);
    }

    [Fact]
    public async Task TheTab_IsAppendedLast_WithItsPanel()
    {
        var index = await fixture.Client.GetStringAsync("/index.html");
        var dom = await fixture.Client.GetStringAsync("/js/dom.js");

        Assert.Contains("id=\"panelWebSearch\"", index);
        Assert.True(index.IndexOf("id=\"tabWebSearch\"", StringComparison.Ordinal) > index.IndexOf("id=\"tabChat\"", StringComparison.Ordinal));
        Assert.Contains("getElementById(\"tabWebSearch\")", dom);
    }

    // The key is write-only: the module never fills an input from the server's response, and renders text with textContent.
    [Fact]
    public async Task TheKeyField_IsWriteOnly_AndNothingIsInjectedAsHtml()
    {
        var module = await fixture.Client.GetStringAsync("/js/websearch.js");

        Assert.DoesNotContain("input.value = p.", module);
        Assert.DoesNotContain("innerHTML = `", module);
        Assert.Contains("type = \"password\"", module);
    }

    // ADR 0164: the any-public-URL toggle is off by default (no `checked`), sits in the Web search panel with its warning, and is saved
    // with the rest of the settings (the PUT carries the whole object, so an absent field would silently re-strict it).
    [Fact]
    public async Task TheAnyPublicUrlToggle_IsOffByDefault_Warns_AndSavesWithTheSettings()
    {
        var index = await fixture.Client.GetStringAsync("/index.html");
        var module = await fixture.Client.GetStringAsync("/js/websearch.js");
        var dom = await fixture.Client.GetStringAsync("/js/dom.js");

        var start = index.IndexOf("id=\"webSearchAnyUrlInput\"", StringComparison.Ordinal);
        Assert.True(start > index.IndexOf("id=\"panelWebSearch\"", StringComparison.Ordinal));
        var tag = index[start..index.IndexOf('>', start)];
        Assert.DoesNotContain("checked", tag);
        Assert.Contains("send parts of your conversation", index);
        Assert.Contains("getElementById(\"webSearchAnyUrlInput\")", dom);
        Assert.Contains("anyPublicUrl: webSearchAnyUrlInput.checked", module);
        Assert.Contains("webSearchAnyUrlInput.checked = view.anyPublicUrl === true", module);
    }
}
