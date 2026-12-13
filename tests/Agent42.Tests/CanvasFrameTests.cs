using System.Net;
using Agent42.Agents;
using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>
/// The canvas frame route (plan-canvas S9, AC16): an html widget is served as a page for a sandboxed iframe under the ARTIFACT
/// policy verbatim. The response header is the safety (gotchas: the CSP header, not the iframe attribute), so it is pinned here
/// against <see cref="AgentApi.ArtifactCsp"/> (which <c>ArtifactsApiTests</c> pins on the artifact routes) and on every miss too.
/// </summary>
public sealed class CanvasFrameTests(CanvasApiFixture fixture) : SharedClusterTests<CanvasApiFixture>(fixture)
{
    private const string IdHeader = "X-MS-CLIENT-PRINCIPAL-ID";
    private const string Page = "<!DOCTYPE html><html><head><title>t</title></head><body><p id=x>hi</p></body></html>";

    private static CanvasAuthor OwnerOf(string user) => new(user, "Owner", CanvasAuthorKind.Owner);

    private Task<HttpResponseMessage> GetAsync(string uri, string user)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Add(IdHeader, user);
        return Fixture.Client.SendAsync(request);
    }

    private async Task<(string CanvasId, string WidgetId)> SeedAsync(string user, string kind, string content)
    {
        var canvas = (await Fixture.Canvases.CreateCanvasAsync(user, OwnerOf(user), "Board")).Data!.Id;
        var added = await Fixture.Canvases.AddWidgetAsync(user, OwnerOf(user), canvas, kind, "w", content);
        Assert.True(added.Ok, added.Message);
        return (canvas, added.Data!.Widget!.Id);
    }

    private static void AssertArtifactPolicy(HttpResponseMessage response)
    {
        var csp = string.Join(";", response.Headers.GetValues("Content-Security-Policy"));
        Assert.Equal(AgentApi.ArtifactCsp, csp);
        Assert.StartsWith("sandbox allow-scripts; default-src 'none';", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("allow-same-origin", csp, StringComparison.Ordinal);
        Assert.Contains("connect-src 'none'", csp, StringComparison.Ordinal);
        Assert.Contains("frame-src https:;", csp, StringComparison.Ordinal);
        Assert.Contains("form-action 'none'", csp, StringComparison.Ordinal);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        Assert.Equal("no-store, private", string.Join(", ", response.Headers.CacheControl!.ToString().Split(", ").Order()));
    }

    [Fact]
    public async Task HtmlWidget_IsServedAsAPage_UnderTheArtifactPolicy()
    {
        const string User = "canvas-frame-ok";
        var (canvas, widget) = await SeedAsync(User, "html", Page);

        var response = await GetAsync($"/api/canvases/{canvas}/widgets/{widget}/frame", User);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType!.MediaType);
        AssertArtifactPolicy(response);
        Assert.Contains("<p id=x>hi</p>", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Frame_AppliesTheAppTheme_ForTheRequestedLookOnly()
    {
        const string User = "canvas-frame-theme";
        var (canvas, widget) = await SeedAsync(User, "html", Page);
        var route = $"/api/canvases/{canvas}/widgets/{widget}/frame";

        var dark = await (await GetAsync(route + "?theme=dark", User)).Content.ReadAsStringAsync();
        Assert.StartsWith("<!DOCTYPE html><html><head>" + ArtifactTheme.Block("dark") + "<title>", dark, StringComparison.Ordinal);

        var light = await (await GetAsync(route + "?theme=light&palette=ocean", User)).Content.ReadAsStringAsync();
        Assert.Contains(ArtifactTheme.Block("light", "ocean"), light, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EveryMiss_IsA404_AndStillSandboxed()
    {
        const string User = "canvas-frame-miss";
        var (canvas, html) = await SeedAsync(User, "html", Page);
        var text = (await Fixture.Canvases.AddWidgetAsync(User, OwnerOf(User), canvas, "text", "t", "hello")).Data!.Widget!.Id;
        var url = (await Fixture.Canvases.AddWidgetAsync(User, OwnerOf(User), canvas, "image", "i", "{\"url\":\"https://example.com/a.png\"}")).Data!.Widget!.Id;

        foreach (var route in new[]
        {
            $"/api/canvases/{canvas}/widgets/{text}/frame",       // not html
            $"/api/canvases/{canvas}/widgets/{url}/frame",        // not html
            $"/api/canvases/{canvas}/widgets/nope/frame",         // unknown widget
            $"/api/canvases/missing/widgets/{html}/frame",        // unknown canvas
        })
        {
            var response = await GetAsync(route, User);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            AssertArtifactPolicy(response);
        }
    }

    [Fact]
    public async Task AnotherUsersWidget_IsA404()
    {
        var (canvas, widget) = await SeedAsync("canvas-frame-owner", "html", Page);

        var response = await GetAsync($"/api/canvases/{canvas}/widgets/{widget}/frame", "canvas-frame-intruder");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        AssertArtifactPolicy(response);
        Assert.DoesNotContain("hi", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WidgetContentRoute_StillServesTheHtmlAsPlainText()
    {
        const string User = "canvas-frame-content";
        var (canvas, widget) = await SeedAsync(User, "html", Page);

        var response = await GetAsync($"/api/canvases/{canvas}/widgets/{widget}/content", User);

        Assert.Equal("text/plain", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
    }
}
