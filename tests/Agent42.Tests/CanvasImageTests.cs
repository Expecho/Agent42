using System.Net;
using System.Text;
using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.DependencyInjection;

namespace Agent42.Tests;

/// <summary>
/// Uploaded canvas images (plan-canvas S9, AC17): the bytes are classified by magic number (png, jpeg, gif, webp; SVG refused),
/// capped per image and per canvas, stored as the widget's content blob, and served by an owner route with the SNIFFED type,
/// <c>nosniff</c> and <c>no-store</c>. Run on the MCP fixture so the base64 path is exercised through the real tool surface.
/// </summary>
public sealed class CanvasImageTests(CanvasMcpFixture fixture) : SharedClusterTests<CanvasMcpFixture>(fixture)
{
    private const string IdHeader = "X-MS-CLIENT-PRINCIPAL-ID";

    // A real 1x1 PNG.
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/q842iQAAAABJRU5ErkJggg==");

    private static byte[] Jpeg => [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0];

    private static byte[] Gif => Encoding.ASCII.GetBytes("GIF89a\x01\0\x01\0\0\0\0;");

    private static byte[] Webp => Encoding.ASCII.GetBytes("RIFF\x1a\0\0\0WEBPVP8 ");

    private static CanvasAuthor OwnerOf(string user) => new(user, "Owner", CanvasAuthorKind.Owner);

    private static string NewUser() => "cimg-" + Guid.NewGuid().ToString("N");

    private InMemoryCanvasBlobs Blobs => (InMemoryCanvasBlobs)Fixture.App.Services.GetRequiredService<ICanvasBlobs>();

    private IReadOnlyList<string> KeysOf(string user, string canvas)
        => [.. Blobs.Keys.Where(k => k.StartsWith(CanvasKeys.BlobPrefix(user, canvas), StringComparison.Ordinal))];

    private async Task<string> NewCanvasAsync(string user)
        => (await Fixture.Canvases.CreateCanvasAsync(user, OwnerOf(user), "Board")).Data!.Id;

    private Task<CanvasResult<CanvasChange>> AddImageAsync(string user, string canvas, byte[] bytes, string? content = null, string kind = "image")
        => Fixture.Canvases.AddWidgetAsync(user, OwnerOf(user), canvas, kind, "pic", content, imageBase64: Convert.ToBase64String(bytes));

    private Task<HttpResponseMessage> GetAsync(string uri, string user)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Add(IdHeader, user);
        return Fixture.Client.SendAsync(request);
    }

    private static string ImageRoute(string canvas, string widget) => $"/api/canvases/{canvas}/widgets/{widget}/image";

    private static byte[] Padded(byte[] head, int length)
    {
        var bytes = new byte[length];
        head.CopyTo(bytes, 0);
        return bytes;
    }

    // ---- serving ----

    [Fact]
    public async Task UploadedPng_IsServedWithTheSniffedType_AndTheHardeningHeaders()
    {
        var user = NewUser();
        var canvas = await NewCanvasAsync(user);
        var added = await AddImageAsync(user, canvas, Png);
        Assert.True(added.Ok, added.Message);
        var widget = added.Data!.Widget!;
        Assert.Equal("image", widget.Kind);
        Assert.Equal(Png.Length, widget.ContentBytes);

        var response = await GetAsync(ImageRoute(canvas, widget.Id), user);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("no-store, private", string.Join(", ", response.Headers.CacheControl!.ToString().Split(", ").Order()));
        Assert.Equal(Png, await response.Content.ReadAsByteArrayAsync());

        // The widget's content is the blobId form (what the validator defines), never the bytes.
        var content = (await Fixture.Canvases.ReadWidgetContentAsync(user, OwnerOf(user), canvas, widget.Id)).Data!.Content;
        Assert.Equal("{\"blobId\":\"" + widget.Id + "\"}", content);
    }

    [Fact]
    public async Task EachSupportedFormat_IsServedWithItsOwnType()
    {
        var user = NewUser();
        var canvas = await NewCanvasAsync(user);

        foreach (var (bytes, type) in new[] { (Jpeg, "image/jpeg"), (Gif, "image/gif"), (Webp, "image/webp") })
        {
            var widget = (await AddImageAsync(user, canvas, bytes)).Data!.Widget!.Id;
            var response = await GetAsync(ImageRoute(canvas, widget), user);
            Assert.Equal(type, response.Content.Headers.ContentType!.MediaType);
        }
    }

    [Fact]
    public async Task ADataUriPrefix_IsTolerated_ButTheBytesStillDecide()
    {
        var user = NewUser();
        var canvas = await NewCanvasAsync(user);

        var ok = await Fixture.Canvases.AddWidgetAsync(
            user, OwnerOf(user), canvas, "image", "p", null, imageBase64: "data:image/png;base64," + Convert.ToBase64String(Png));
        Assert.True(ok.Ok, ok.Message);

        // A "png" label over SVG text is still SVG text.
        var svg = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"/>");
        var refused = await Fixture.Canvases.AddWidgetAsync(
            user, OwnerOf(user), canvas, "image", "p", null, imageBase64: "data:image/png;base64," + Convert.ToBase64String(svg));
        Assert.Equal(CanvasOutcome.Invalid, refused.Status);
    }

    // ---- refusals (nothing is stored) ----

    [Fact]
    public async Task Refusals_StoreNothing()
    {
        var user = NewUser();
        var canvas = await NewCanvasAsync(user);
        var svg = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>");
        var cases = new (string Name, Task<CanvasResult<CanvasChange>> Result, string Fragment)[]
        {
            ("oversize", AddImageAsync(user, canvas, Padded(Png, CanvasLimits.MaxImageBytes + 1)), "larger than"),
            ("text bytes", AddImageAsync(user, canvas, Encoding.UTF8.GetBytes("not an image")), "not a PNG"),
            ("svg", AddImageAsync(user, canvas, svg), "SVG"),
            ("empty", AddImageAsync(user, canvas, []), "empty"),
            ("both content and upload", AddImageAsync(user, canvas, Png, content: "{\"url\":\"https://example.com/a.png\"}"), "not both"),
            ("upload for a text widget", AddImageAsync(user, canvas, Png, kind: "text"), "only for image"),
            (
                "bad base64",
                Fixture.Canvases.AddWidgetAsync(user, OwnerOf(user), canvas, "image", "p", null, imageBase64: "%%%not base64%%%"),
                "base64"),
        };

        foreach (var (name, task, fragment) in cases)
        {
            var result = await task;
            Assert.Equal(CanvasOutcome.Invalid, result.Status);
            Assert.True(result.Message.Contains(fragment, StringComparison.OrdinalIgnoreCase), $"{name}: {result.Message}");
        }

        Assert.Empty(KeysOf(user, canvas));
        Assert.Empty((await Fixture.Canvases.GetCanvasAsync(user, OwnerOf(user), canvas)).Data!.Widgets);
    }

    [Fact]
    public async Task AnImageAtTheCap_IsAccepted()
    {
        var user = NewUser();
        var canvas = await NewCanvasAsync(user);

        Assert.True((await AddImageAsync(user, canvas, Padded(Png, CanvasLimits.MaxImageBytes))).Ok);
    }

    [Fact]
    public async Task TheBlobIdForm_CannotClaimAnUpload()
    {
        var user = NewUser();
        var canvas = await NewCanvasAsync(user);
        var added = await AddImageAsync(user, canvas, Png);
        var widget = added.Data!.Widget!.Id;

        var forged = await Fixture.Canvases.AddWidgetAsync(user, OwnerOf(user), canvas, "image", "p", "{\"blobId\":\"" + widget + "\"}");
        var update = await Fixture.Canvases.UpdateWidgetAsync(user, OwnerOf(user), canvas, widget, null, "{\"blobId\":\"abcdefgh12345678\"}");

        Assert.Equal(CanvasOutcome.Invalid, forged.Status);
        Assert.Equal(CanvasOutcome.Invalid, update.Status);
    }

    [Fact]
    public async Task PerCanvasByteCap_RefusesTheOverflowingImage_AndLeavesNoBlob()
    {
        var user = NewUser();
        var canvas = await NewCanvasAsync(user);
        var fit = (int)(CanvasLimits.MaxTotalBlobBytesPerCanvas / CanvasLimits.MaxImageBytes);
        for (var i = 0; i < fit; i++)
        {
            Assert.True((await AddImageAsync(user, canvas, Padded(Png, CanvasLimits.MaxImageBytes))).Ok, "image " + i);
        }

        var over = await AddImageAsync(user, canvas, Png);

        Assert.Equal(CanvasOutcome.LimitReached, over.Status);
        Assert.Equal(fit, KeysOf(user, canvas).Count);
    }

    // ---- scoping ----

    [Fact]
    public async Task OtherUsersAndOtherCanvases_AreA404()
    {
        var user = NewUser();
        var canvas = await NewCanvasAsync(user);
        var other = await NewCanvasAsync(user);
        var widget = (await AddImageAsync(user, canvas, Png)).Data!.Widget!.Id;

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(ImageRoute(canvas, widget), user)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(ImageRoute(canvas, widget), NewUser())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(ImageRoute(other, widget), user)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(ImageRoute("missing", widget), user)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(ImageRoute(canvas, "nope"), user)).StatusCode);
    }

    [Fact]
    public async Task OnlyAnUploadedImage_HasAnImageRoute()
    {
        var user = NewUser();
        var canvas = await NewCanvasAsync(user);
        var url = (await Fixture.Canvases.AddWidgetAsync(user, OwnerOf(user), canvas, "image", "u", "{\"url\":\"https://example.com/a.png\"}")).Data!.Widget!.Id;
        var text = (await Fixture.Canvases.AddWidgetAsync(user, OwnerOf(user), canvas, "text", "t", "hello")).Data!.Widget!.Id;

        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(ImageRoute(canvas, url), user)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(ImageRoute(canvas, text), user)).StatusCode);
    }

    // ---- lifecycle: no blob outlives its widget ----

    [Fact]
    public async Task ReplacingRemovingAndDeleting_RemoveTheBlobs()
    {
        var user = NewUser();
        var canvas = await NewCanvasAsync(user);
        var widget = (await AddImageAsync(user, canvas, Png)).Data!.Widget!.Id;
        var first = Assert.Single(KeysOf(user, canvas));
        Assert.True(CanvasKeys.IsImageBlob(first));

        // A new upload replaces the bytes; the old blob is kept as a revision (history), so both are held.
        var replaced = await Fixture.Canvases.UpdateWidgetAsync(user, OwnerOf(user), canvas, widget, null, null, imageBase64: Convert.ToBase64String(Gif));
        Assert.True(replaced.Ok, replaced.Message);
        Assert.Single(KeysOf(user, canvas), k => k != first);
        Assert.Contains(first, KeysOf(user, canvas));
        Assert.Equal("image/gif", (await GetAsync(ImageRoute(canvas, widget), user)).Content.Headers.ContentType!.MediaType);

        // Switching to a url image supersedes the upload (kept as a revision); the route is then a 404.
        var toUrl = await Fixture.Canvases.UpdateWidgetAsync(user, OwnerOf(user), canvas, widget, null, "{\"url\":\"https://example.com/a.png\"}");
        Assert.True(toUrl.Ok, toUrl.Message);
        Assert.Single(KeysOf(user, canvas), k => !CanvasKeys.IsImageBlob(k));
        Assert.Equal(3, KeysOf(user, canvas).Count);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(ImageRoute(canvas, widget), user)).StatusCode);

        // Remove (frees the widget's revisions too), then delete the canvas.
        var again = (await AddImageAsync(user, canvas, Png)).Data!.Widget!.Id;
        Assert.True((await Fixture.Canvases.RemoveWidgetAsync(user, OwnerOf(user), canvas, again)).Ok);
        Assert.Equal(3, KeysOf(user, canvas).Count);
        Assert.True((await Fixture.Canvases.DeleteCanvasAsync(user, OwnerOf(user), canvas)).Ok);
        Assert.Empty(KeysOf(user, canvas));
    }

    [Fact]
    public async Task UpdatingAnImageWidgetWithBadBytes_KeepsTheOldImage()
    {
        var user = NewUser();
        var canvas = await NewCanvasAsync(user);
        var widget = (await AddImageAsync(user, canvas, Png)).Data!.Widget!.Id;

        var bad = await Fixture.Canvases.UpdateWidgetAsync(
            user, OwnerOf(user), canvas, widget, null, null, imageBase64: Convert.ToBase64String(Encoding.UTF8.GetBytes("<svg/>")));

        Assert.Equal(CanvasOutcome.Invalid, bad.Status);
        Assert.Equal(Png, await (await GetAsync(ImageRoute(canvas, widget), user)).Content.ReadAsByteArrayAsync());
    }

    // ---- the MCP path, end to end ----

    [Fact]
    public async Task McpBase64_ThroughTheToolSurface_IsServedToTheOwner()
    {
        var user = NewUser();
        var canvas = await NewCanvasAsync(user);
        var saved = await Cluster.GrainFactory.GetGrain<ICanvasAgentRegistryGrain>(user)
            .MintAsync(new CanvasAgentSpec { Name = "pic bot", AllCanvases = true });
        var key = saved.RawKey!;

        // The description the model reads carries the base64 form.
        var tools = await RpcAsync(key, "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\",\"params\":{}}");
        var add = tools.GetProperty("result").GetProperty("tools").EnumerateArray()
            .First(t => t.GetProperty("name").GetString() == "canvas_add_widget");
        Assert.Contains("imageBase64", add.GetProperty("description").GetString(), StringComparison.Ordinal);

        var added = await CallAsync(key, "canvas_add_widget", new
        {
            canvasId = canvas,
            kind = "image",
            title = "pixel",
            imageBase64 = Convert.ToBase64String(Png),
            mimeType = "image/svg+xml",
        });
        Assert.False(added.IsError, added.Text);
        var widget = JsonDocument.Parse(added.Text).RootElement.GetProperty("widgetId").GetString()!;

        var served = await GetAsync(ImageRoute(canvas, widget), user);
        Assert.Equal("image/png", served.Content.Headers.ContentType!.MediaType);
        Assert.Equal(Png, await served.Content.ReadAsByteArrayAsync());

        // An SVG over the same tool is refused in band.
        var svg = await CallAsync(key, "canvas_add_widget", new
        {
            canvasId = canvas,
            kind = "image",
            title = "svg",
            imageBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("<svg/>")),
        });
        Assert.True(svg.IsError);
        Assert.Contains("SVG", svg.Text, StringComparison.Ordinal);

        // canvas_update_widget replaces the upload.
        var updated = await CallAsync(key, "canvas_update_widget", new { canvasId = canvas, widgetId = widget, imageBase64 = Convert.ToBase64String(Gif) });
        Assert.False(updated.IsError, updated.Text);
        Assert.Equal("image/gif", (await GetAsync(ImageRoute(canvas, widget), user)).Content.Headers.ContentType!.MediaType);
    }

    private async Task<JsonElement> RpcAsync(string key, string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, CanvasMcpLimits.RoutePrefix)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        request.Headers.Add("X-Api-Key", key);
        using var response = await Fixture.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        var marker = body.IndexOf("data:", StringComparison.Ordinal);
        Assert.True(marker >= 0, $"No SSE data frame in: {body}");
        return JsonDocument.Parse(body[(marker + "data:".Length)..].Trim()).RootElement.Clone();
    }

    private async Task<(string Text, bool IsError)> CallAsync(string key, string tool, object arguments)
    {
        var envelope = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":"
            + JsonSerializer.Serialize(tool) + ",\"arguments\":" + JsonSerializer.Serialize(arguments) + "}}";
        var root = await RpcAsync(key, envelope);
        if (root.TryGetProperty("error", out var error))
        {
            return (error.GetProperty("message").GetString() ?? "", true);
        }

        var result = root.GetProperty("result");
        var text = string.Concat(result.GetProperty("content").EnumerateArray().Select(c => c.GetProperty("text").GetString()));
        return (text, result.TryGetProperty("isError", out var flag) && flag.GetBoolean());
    }
}
