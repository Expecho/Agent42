using System.Net;
using System.Text.RegularExpressions;

namespace Agent42.Tests;

/// <summary>
/// Guards the Canvas owner page (ADR 0166), served through the shared <see cref="StaticAssetsServerFixture"/> and
/// asserted on its source text, like <see cref="FleetPageAssetsTests"/> (the repo has no JS runner by design).
///
/// <para><b>This class must never use <c>GetAppScriptAsync()</c>.</b> <c>wwwroot/canvas/</c> is a classic script outside
/// the <c>main.js</c> module graph, so every other source-text guard is blind to it.</para>
/// </summary>
[Collection("StaticAssets")]
public sealed class CanvasPageAssetsTests(StaticAssetsServerFixture fixture)
{
    private readonly HttpClient _client = fixture.Client;

    // ADR 0168: the owner page now holds a one-click consequential action, so only this origin may frame it. The share viewer and the
    // fleet page are other surfaces and must not inherit the header.
    [Fact]
    public async Task OnlyTheOwnerCanvasPage_CarriesFrameAncestorsSelf()
    {
        foreach (var path in new[] { "/canvas/", "/canvas/canvas.js" })
        {
            var response = await _client.GetAsync(path);
            Assert.Equal(["frame-ancestors 'self'"], response.Headers.GetValues("Content-Security-Policy"));
        }

        foreach (var path in new[] { "/shared/canvas.html", "/fleet/", "/" })
        {
            var response = await _client.GetAsync(path);
            Assert.False(response.Headers.Contains("Content-Security-Policy"), path);
        }
    }

    [Fact]
    public async Task CanvasPage_AndAssets_AreServed()
    {
        var bare = await _client.GetAsync("/canvas");
        Assert.Equal(HttpStatusCode.MovedPermanently, bare.StatusCode);

        foreach (var (path, type) in new[] { ("/canvas/", "text/html"), ("/canvas/canvas.css", "text/css"), ("/canvas/canvas.js", "text/javascript") })
        {
            var response = await _client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(type, response.Content.Headers.ContentType?.MediaType);
        }
    }

    // The page writes (POST/PATCH/DELETE). Under no-referrer the browser sends `Origin: null` on those and Easy Auth answers
    // with a bare 403 that never reaches the app.
    [Fact]
    public async Task CanvasPage_ReferrerPolicy_KeepsTheOriginOnWrites()
    {
        var page = await _client.GetStringAsync("/canvas/");

        var policy = Regex.Match(page, "<meta\\s+name=\"referrer\"\\s+content=\"(?<value>[^\"]+)\"");
        Assert.True(policy.Success, "The canvas page has no referrer meta");
        Assert.Equal("same-origin", policy.Groups["value"].Value);
    }

    // The page is classic scripts, sanitizer first, and agent content never reaches innerHTML except through DOMPurify.
    [Fact]
    public async Task CanvasPage_LoadsSanitizerBeforeThePageScript_AndUsesNoModules()
    {
        var page = await _client.GetStringAsync("/canvas/");

        Assert.DoesNotContain("type=\"module\"", page, StringComparison.Ordinal);
        var purify = page.IndexOf("/shared/lib/purify.min.js", StringComparison.Ordinal);
        var script = page.IndexOf("src=\"canvas.js\"", StringComparison.Ordinal);
        Assert.True(purify >= 0 && script > purify, "purify.min.js must load before canvas.js");
    }

    // The code widget highlights through the shared renderer, which silently skips highlighting when hljs is undefined: the owner page
    // must ship highlight.js (and both themes) before richtext.js, like the share viewer does.
    [Fact]
    public async Task CanvasPage_LoadsHighlightJsAndBothThemesBeforeTheRichRenderer()
    {
        var page = await _client.GetStringAsync("/canvas/");

        var hljs = page.IndexOf("/shared/lib/highlight/highlight.min.js", StringComparison.Ordinal);
        var rich = page.IndexOf("/shared/lib/richtext.js", StringComparison.Ordinal);
        Assert.True(hljs >= 0 && rich > hljs, "highlight.min.js must load before richtext.js");
        Assert.Contains("data-hljs-theme=\"light\"", page, StringComparison.Ordinal);
        Assert.Contains("data-hljs-theme=\"dark\"", page, StringComparison.Ordinal);
    }

    // The code widget never lets a language name steer the diagram or chart renderers (defence in depth beside the validator).
    [Theory]
    [InlineData("/canvas/canvas.js")]
    [InlineData("/shared/canvas-viewer.js")]
    public async Task CodeRenderer_KeepsMermaidAndChartOutOfTheRichRenderer(string path)
    {
        var script = await _client.GetStringAsync(path);

        Assert.Contains("lang !== \"mermaid\" && lang !== \"chart\"", script, StringComparison.Ordinal);
        Assert.Contains("hljs.getLanguage(lang)", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CanvasJs_RendersAgentContentSafely()
    {
        var script = await _client.GetStringAsync("/canvas/canvas.js");

        // The only innerHTML write takes sanitizer output.
        Assert.Single(Regex.Matches(script, @"\.innerHTML\s*="));
        Assert.Contains("body.innerHTML = sanitizeMarkdown(text);", script, StringComparison.Ordinal);
        Assert.Contains("DOMPurify.sanitize(marked.parse(text || \"\")", script, StringComparison.Ordinal);
        // Links: http/https only, never a referrer or an opener. Images: https only, no referrer.
        Assert.Contains("u.protocol === \"http:\" || u.protocol === \"https:\"", script, StringComparison.Ordinal);
        Assert.Contains("rel: \"noopener noreferrer\"", script, StringComparison.Ordinal);
        Assert.Contains("referrerpolicy: \"no-referrer\"", script, StringComparison.Ordinal);
        // No browser dialogs: confirmations use the page's own dialog.
        Assert.DoesNotContain("window.confirm", script, StringComparison.Ordinal);
        Assert.DoesNotContain("window.alert", script, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?<![\w.])(alert|confirm|prompt)\(", script);
    }

    // ADR 0166 amendment (infinite board): the strip clamps are gone from the owner page and the viewer draws from a bounding box.
    [Fact]
    public async Task CanvasJs_NoLongerClampsGesturesToTheStrip()
    {
        var script = await _client.GetStringAsync("/canvas/canvas.js");

        Assert.DoesNotContain("MAX_Y", script, StringComparison.Ordinal);
        Assert.DoesNotContain("COLUMNS - f.w", script, StringComparison.Ordinal);
        Assert.DoesNotContain("COLUMNS - f.x", script, StringComparison.Ordinal);
        Assert.Contains("MAX_COORD", script, StringComparison.Ordinal);
        Assert.Contains("MAX_W", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CanvasViewerJs_DrawsFromTheBoundingBox_WithAScaleFloor()
    {
        var script = await _client.GetStringAsync("/shared/canvas-viewer.js");

        Assert.Contains("S.origin", script, StringComparison.Ordinal);
        Assert.Contains("MIN_SCALE", script, StringComparison.Ordinal);
        Assert.DoesNotContain("w.x * COL + INSET", script, StringComparison.Ordinal);
    }

    // The stream rule: a delta at or below the snapshot revision is already in the snapshot.
    [Fact]
    public async Task CanvasJs_DropsDeltasAtOrBelowTheSnapshotRevision()
    {
        var script = await _client.GetStringAsync("/canvas/canvas.js");

        Assert.Contains("d.rev <= S.snapRev", script, StringComparison.Ordinal);
        Assert.Contains("addEventListener(\"resnapshot\"", script, StringComparison.Ordinal);
    }
    // ADR 0167 (amended): the Maps key lives in the chat's Settings dialog, not on /canvas/. The key is write-only: a password input
    // that is cleared when sent, only the /api/maps-key endpoints, and no place that stores or renders a key value.
    [Fact]
    public async Task MapsKey_IsAWriteOnlyPasswordInput_InSettings_AndGoneFromTheCanvasPage()
    {
        var canvas = await _client.GetStringAsync("/canvas/");
        var settings = await _client.GetStringAsync("/");
        var script = await _client.GetStringAsync("/js/maps.js");

        Assert.DoesNotContain("mapsPanel", canvas, StringComparison.Ordinal);
        Assert.Contains("id=\"panelMaps\"", settings, StringComparison.Ordinal);
        Assert.Contains("id=\"mapsKeyInput\" type=\"password\"", settings, StringComparison.Ordinal);
        Assert.Contains("\"/api/maps-key\"", script, StringComparison.Ordinal);
        Assert.Contains("mapsKeyInput.value = \"\";", script, StringComparison.Ordinal);
        Assert.DoesNotContain("localStorage.setItem(\"maps", script, StringComparison.Ordinal);
    }

    // The account avatar (ADR 0169) is on /canvas/ and /fleet/ too, from one shared script.
    [Theory]
    [InlineData("/canvas/")]
    [InlineData("/fleet/")]
    public async Task ShellPages_ShowTheAccountAvatar(string path)
    {
        var page = await _client.GetStringAsync(path);

        Assert.Contains("id=\"account\"", page, StringComparison.Ordinal);
        Assert.Contains("/shared/account.js", page, StringComparison.Ordinal);
    }
    // ADR 0167: a map is drawn by the SERVER. Neither page may know Google, a Static Maps URL or a key: it only fetches the map route.
    [Theory]
    [InlineData("/canvas/canvas.js", "widgetRoute(rec, \"map\")")]
    [InlineData("/shared/canvas-viewer.js", "widgetUrl(rec.w.id, \"map\")")]
    public async Task MapRenderer_OnlyFetchesTheServerRoute_AndKnowsNoGoogleOrKey(string path, string route)
    {
        var script = await _client.GetStringAsync(path);

        Assert.Contains(route, script, StringComparison.Ordinal);
        Assert.DoesNotContain("googleapis", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("staticmap", script, StringComparison.OrdinalIgnoreCase);
        Assert.Single(Regex.Matches(script, @"\.innerHTML\s*="));
    }

    // The owner page shares the chat/fleet shell: tokens, buttons, sidebar and mobile flyout come from shared/shell.css, linked between
    // themes.css and the page's own css (ADR 0166 amendment).
    [Fact]
    public async Task CanvasPage_LinksSharedShellBeforeItsOwnCss()
    {
        var page = await _client.GetStringAsync("/canvas/");

        var themes = page.IndexOf("href=\"/shared/themes.css\"", StringComparison.Ordinal);
        var shell = page.IndexOf("href=\"/shared/shell.css\"", StringComparison.Ordinal);
        var own = page.IndexOf("href=\"canvas.css\"", StringComparison.Ordinal);
        Assert.True(themes >= 0 && shell > themes && own > shell, "link order must be themes.css, shell.css, canvas.css");
    }

    // canvas.js binds these by id: each must exist exactly once. The canvas <select> is gone, replaced by the sidebar list.
    [Fact]
    public async Task CanvasPage_HasEveryIdTheScriptBindsTo()
    {
        var page = await _client.GetStringAsync("/canvas/");
        var script = await _client.GetStringAsync("/canvas/canvas.js");

        var bound = Regex.Matches(script, "\\$\\(\"#([A-Za-z][A-Za-z0-9]*)\"\\)").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.NotEmpty(bound);
        foreach (var id in bound)
            Assert.True(Regex.Matches(page, $"\\bid=\"{id}\"").Count == 1, $"#{id} must appear exactly once in /canvas/");

        Assert.DoesNotContain("canvasSelect", page, StringComparison.Ordinal);
        Assert.DoesNotContain("canvasSelect", script, StringComparison.Ordinal);
        foreach (var id in new[] { "sidebar", "canvasList", "canvasSearch", "canvasTitle", "moreMenu", "menuBtn", "navBackdrop", "newBtn", "renameBtn", "deleteBtn", "retentionSelect" })
            Assert.Contains($"id=\"{id}\"", page, StringComparison.Ordinal);
    }

    // The sidebar rows and the page title show agent-influenced names: text only, never markup, and one Escape ranking.
    [Fact]
    public async Task CanvasJs_SetsListAndTitleAsText_AndRanksEscape()
    {
        var script = await _client.GetStringAsync("/canvas/canvas.js");

        var list = script[script.IndexOf("function renderCanvasList()", StringComparison.Ordinal)..script.IndexOf("function renderPicker()", StringComparison.Ordinal)];
        Assert.Contains("text: c.title", list, StringComparison.Ordinal);
        Assert.DoesNotContain("innerHTML", list, StringComparison.Ordinal);
        Assert.Contains("$(\"#canvasTitle\").textContent", script, StringComparison.Ordinal);
        var escape = script[script.IndexOf("e.key !== \"Escape\"", StringComparison.Ordinal)..];
        var order = new[] { "closeMenu()", "closeNav()", "closeHistory()", "closeDrawer()", "closeShare()" }
            .Select(call => escape.IndexOf(call, StringComparison.Ordinal)).ToArray();
        Assert.All(order, i => Assert.True(i >= 0));
        Assert.Equal(order.OrderBy(i => i), order);
    }

    // ADR 0166 amendment (tags, times, filter, group by tag): tags are untrusted agent text, so they only reach the page as text; the
    // hooks exist; a filtered-out widget must really disappear (the .widget display rule beats the UA [hidden] rule); and the grouped
    // view is read-only, with ONE geometry reader that growWorld, place and the focus link all go through.
    [Fact]
    public async Task CanvasJs_Tags_AreText_AndTheFilterAndGroupHooksExist()
    {
        var page = await _client.GetStringAsync("/canvas/");
        var script = await _client.GetStringAsync("/canvas/canvas.js");
        var css = await _client.GetStringAsync("/canvas/canvas.css");

        foreach (var id in new[] { "tagBar", "viewBoard", "viewTag" })
            Assert.Contains($"id=\"{id}\"", page, StringComparison.Ordinal);
        var block = script[script.IndexOf("// ---------- tags, times, filter", StringComparison.Ordinal)..script.IndexOf("// ---------- widget expiry", StringComparison.Ordinal)];
        Assert.DoesNotContain("innerHTML", block, StringComparison.Ordinal);
        Assert.DoesNotContain("insertAdjacentHTML", block, StringComparison.Ordinal);
        Assert.Contains("text: t,", block, StringComparison.Ordinal);                       // the chip on a widget
        Assert.Contains("text: `${t} · ${n}`", block, StringComparison.Ordinal);            // the chip in the filter bar
        Assert.Contains("text: hd.collapsed", block, StringComparison.Ordinal);
        Assert.Contains("el.textContent = Number.isFinite(updated)", block, StringComparison.Ordinal);
        Assert.DoesNotMatch("querySelector(All)?\\([^)]*\\$\\{", block);                      // never a selector built from a tag
        Assert.Contains("\"agent42.canvas.view.\"", script, StringComparison.Ordinal);
        Assert.Contains("setInterval(", script, StringComparison.Ordinal);
        Assert.Contains("clearInterval(S.tick)", script, StringComparison.Ordinal);
        Assert.Matches("\\.widget\\[hidden\\]\\s*\\{\\s*display:\\s*none", css);
    }

    [Fact]
    public async Task CanvasJs_GroupedView_IsReadOnly_AndEveryGeometryReaderGoesThroughEffective()
    {
        var script = await _client.GetStringAsync("/canvas/canvas.js");

        var gesture = script[script.IndexOf("function startGesture(", StringComparison.Ordinal)..];
        Assert.StartsWith("function startGesture(ev, rec, handle, mode) {\r\n    if (S.group.on) return;", gesture.Replace("\n", "\r\n").Replace("\r\r\n", "\r\n"), StringComparison.Ordinal);
        foreach (var reader in new[] { "function place(", "function growWorld(", "function focusLinked(" })
        {
            var start = script.IndexOf(reader, StringComparison.Ordinal);
            var body = script[start..script.IndexOf("\n  }", start, StringComparison.Ordinal)];
            Assert.True(body.Contains("effective(", StringComparison.Ordinal), reader + " must read its geometry through effective()");
            Assert.DoesNotMatch("rec\\.w\\.(x|y|w|h)\\b", body);
        }
    }
}
