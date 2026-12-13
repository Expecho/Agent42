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

    // The stream rule: a delta at or below the snapshot revision is already in the snapshot.
    [Fact]
    public async Task CanvasJs_DropsDeltasAtOrBelowTheSnapshotRevision()
    {
        var script = await _client.GetStringAsync("/canvas/canvas.js");

        Assert.Contains("d.rev <= S.snapRev", script, StringComparison.Ordinal);
        Assert.Contains("addEventListener(\"resnapshot\"", script, StringComparison.Ordinal);
    }
    // ADR 0167: the Maps key drawer. The key is write-only: a password input that is cleared when sent, only the /api/maps-key
    // endpoints, and no place that stores or renders a key value.
    [Fact]
    public async Task MapsDrawer_IsAWriteOnlyPasswordInput()
    {
        var page = await _client.GetStringAsync("/canvas/");
        var script = await _client.GetStringAsync("/canvas/canvas.js");

        Assert.Contains("id=\"mapsPanel\"", page, StringComparison.Ordinal);
        Assert.Contains("id=\"mapsBtn\"", page, StringComparison.Ordinal);
        Assert.Contains("type: \"password\"", script, StringComparison.Ordinal);
        Assert.Contains("api(\"PUT\", \"/api/maps-key\"", script, StringComparison.Ordinal);
        Assert.Contains("input.value = \"\";", script, StringComparison.Ordinal);
        Assert.DoesNotContain("localStorage.setItem(\"maps", script, StringComparison.Ordinal);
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
}
