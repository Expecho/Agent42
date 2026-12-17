using System.Text.RegularExpressions;

namespace Agent42.Tests;

/// <summary>
/// Guards the public canvas viewer (ADR 0166 MR-D), served through the shared <see cref="StaticAssetsServerFixture"/> and
/// asserted on its source text like <see cref="ShareLinkAssetsTests"/> (the repo has no JS runner by design). The page is a
/// classic script under <c>/shared/</c>, outside the <c>main.js</c> module graph, so no other source-text guard sees it.
/// </summary>
[Collection("StaticAssets")]
public sealed class CanvasShareViewerAssetsTests(StaticAssetsServerFixture fixture)
{
    private readonly HttpClient _client = fixture.Client;

    [Fact]
    public async Task Viewer_IsReadOnly_SelfContained_AndKeepsTheTokenOutOfReferers()
    {
        var page = await _client.GetStringAsync("/shared/canvas.html");

        Assert.Contains("read-only", page, StringComparison.Ordinal);
        Assert.Contains("noindex", page, StringComparison.Ordinal);
        Assert.Contains("<meta name=\"referrer\" content=\"no-referrer\"", page, StringComparison.Ordinal);
        Assert.Contains("canvas-viewer.js", page, StringComparison.Ordinal);
        Assert.DoesNotContain("type=\"module\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("../", page, StringComparison.Ordinal);
        Assert.DoesNotContain("src=\"/", page, StringComparison.Ordinal);
        Assert.DoesNotContain("styles.css", page, StringComparison.Ordinal);
        Assert.DoesNotContain("/canvas/", page, StringComparison.Ordinal);

        // The sanitizer loads before the page script.
        var purify = page.IndexOf("lib/purify.min.js", StringComparison.Ordinal);
        Assert.True(purify >= 0 && page.IndexOf("src=\"canvas-viewer.js\"", StringComparison.Ordinal) > purify);

        foreach (var path in new[] { "/shared/canvas-viewer.js", "/shared/canvas-viewer.css" })
        {
            (await _client.GetAsync(path)).EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task ViewerScript_PollsOnlyTheShareRoutes_AndSendsNoCredentials()
    {
        var script = await _client.GetStringAsync("/shared/canvas-viewer.js");

        Assert.Contains("location.hash", script, StringComparison.Ordinal);
        Assert.Contains("/api/share/canvas/", script, StringComparison.Ordinal);
        // Every API literal is under the public share routes, never the owner's authenticated /api/canvases.
        Assert.DoesNotContain("/api/canvases", script, StringComparison.Ordinal);
        Assert.DoesNotContain("/api/canvas-", script, StringComparison.Ordinal);
        // Polling is the floor: paused while hidden, backing off.
        Assert.Contains("visibilitychange", script, StringComparison.Ordinal);
        Assert.Contains("document.hidden", script, StringComparison.Ordinal);
        Assert.Contains("res.status === 429", script, StringComparison.Ordinal);
        Assert.Contains("credentials: \"omit\"", script, StringComparison.Ordinal);
        // Read only: no write verb anywhere.
        Assert.DoesNotMatch("method:\\s*[\"'](POST|PUT|PATCH|DELETE)", script);
    }

    [Fact]
    public async Task ViewerScript_OpensTheLiveStreamOnlyWhenTheSnapshotAdvertisesIt_AndFallsBackToPolling()
    {
        var script = await _client.GetStringAsync("/shared/canvas-viewer.js");

        // One EventSource, on the public events route (a literal, so EasyAuthExclusionTests can check it), and only when the
        // server advertised it: with the flag off the snapshot has no `live`, so the viewer never tries.
        Assert.Single(Regex.Matches(script, @"new EventSource\("));
        Assert.Contains("`/api/share/canvas/${enc}/events`", script, StringComparison.Ordinal);
        Assert.Contains("if (snapshot.live === true) startLive();", script, StringComparison.Ordinal);
        // Fallback: any error, a stream silent for the first-event window, and a resnapshot all return to polling; two failures stick.
        Assert.Contains("es.onerror = () => leaveLive(true);", script, StringComparison.Ordinal);
        Assert.Contains("LIVE_FIRST_EVENT_MS", script, StringComparison.Ordinal);
        // A stall watchdog re-armed by EVERY event (ping and snapshot included): EventSource hides comment keep-alives.
        Assert.Contains("addEventListener(\"ping\", () => armWatchdog(LIVE_STALL_MS))", script, StringComparison.Ordinal);
        Assert.Contains("LIVE_STALL_MS", script, StringComparison.Ordinal);
        Assert.Matches(@"function onLive\(event, handler\) \{\s*armWatchdog\(LIVE_STALL_MS\);", script);
        Assert.Contains("addEventListener(\"resnapshot\"", script, StringComparison.Ordinal);
        Assert.Contains("S.liveFailures >= LIVE_MAX_FAILURES", script, StringComparison.Ordinal);
        // Deltas apply by revision, and a hidden tab gives its stream slot back.
        Assert.Contains("d.rev <= S.rev", script, StringComparison.Ordinal);
        Assert.Contains("closeLive()", script, StringComparison.Ordinal);
        // The live handlers add no second HTML sink (the single-innerHTML guard below still holds) and send nothing.
        Assert.DoesNotMatch(@"EventSource\([^)]*,\s*\{\s*withCredentials", script);
    }

    [Fact]
    public async Task ViewerScript_RendersAgentContentSafely()
    {
        var script = await _client.GetStringAsync("/shared/canvas-viewer.js");

        // The only innerHTML write takes sanitizer output (and no image tag survives it: a tracking pixel).
        Assert.Single(Regex.Matches(script, @"\.innerHTML\s*="));
        Assert.Contains("body.innerHTML = sanitizeMarkdown(text);", script, StringComparison.Ordinal);
        Assert.Contains("DOMPurify.sanitize(marked.parse(text || \"\")", script, StringComparison.Ordinal);
        Assert.Contains("FORBID_TAGS: [\"img\"", script, StringComparison.Ordinal);
        Assert.Contains("rel: \"noopener noreferrer\"", script, StringComparison.Ordinal);
        Assert.Contains("referrerpolicy: \"no-referrer\"", script, StringComparison.Ordinal);
        // html only in a sandboxed iframe without allow-same-origin, never srcdoc.
        Assert.Contains("sandbox: \"allow-scripts\"", script, StringComparison.Ordinal);
        Assert.DoesNotContain("allow-same-origin", script, StringComparison.Ordinal);
        Assert.DoesNotContain("srcdoc", script, StringComparison.OrdinalIgnoreCase);
        // No author id reaches the page: the badge is a name and a kind.
        Assert.DoesNotContain("authorId", script, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?<![\w.])(alert|confirm|prompt)\(", script);
    }

    // ADR 0166 amendment (tags and times): the viewer shows them as text; there is no filter or grouping here, and no markup path.
    [Fact]
    public async Task Viewer_ShowsTagsAndTimes_AsText()
    {
        var script = await _client.GetStringAsync("/shared/canvas-viewer.js");
        var css = await _client.GetStringAsync("/shared/canvas-viewer.css");

        Assert.Contains("h(\"span\", { class: \"tag-chip\", text: t })", script, StringComparison.Ordinal);
        Assert.Contains("rec.times.textContent = Number.isFinite(updated)", script, StringComparison.Ordinal);
        Assert.Contains("w.createdUtc", script, StringComparison.Ordinal);
        Assert.Contains(".tag-chip", css, StringComparison.Ordinal);
        var block = script[script.IndexOf("function renderTimes(", StringComparison.Ordinal)..script.IndexOf("function upsert(", StringComparison.Ordinal)];
        Assert.DoesNotContain("innerHTML", block, StringComparison.Ordinal);
    }
}
