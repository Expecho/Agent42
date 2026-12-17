using System.Text.Json.Serialization;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>The owner's view of a canvas link. <see cref="Url"/> is null when the canvas is not shared. The raw token rides the URL fragment only.</summary>
public sealed record CanvasShareResponse(bool Enabled, string? Url, bool IncludeHtmlAndImages);

/// <summary><see cref="IncludeHtmlAndImages"/> defaults to false when the body omits it (D7: off unless the owner ticks it).</summary>
public sealed record CanvasShareRequest(bool Enabled, bool IncludeHtmlAndImages);

/// <summary>
/// A widget in the PUBLIC snapshot: an allowlist, never <see cref="CanvasWidgetRecord"/>. The author is a display name and a kind;
/// there is no author id (an agent id is an internal handle), no blob key and no byte count.
/// </summary>
public sealed record SharedCanvasWidgetResponse(
    string Id, string Kind, string Title, string AuthorName, string AuthorKind, int X, int Y, int W, int H, int Z, int Rev,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? CreatedUtc = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? UpdatedUtc = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Tags = null)
{
    /// <summary>The allowlisted view of a widget, shared by the snapshot and the live stream (ADR 0166 amendment: tags and times are shown, absent when unknown or empty).</summary>
    internal static SharedCanvasWidgetResponse From(CanvasWidgetRecord w)
        => new(w.Id, w.Kind, w.Title, w.AuthorName, w.AuthorKind, w.X, w.Y, w.W, w.H, w.Z, w.Rev,
            w.CreatedUtc == default ? null : w.CreatedUtc, w.ContentWhenUtc == default ? null : w.ContentWhenUtc, w.Tags.Count == 0 ? null : [.. w.Tags]);
}

/// <summary>
/// What a share link's viewer gets of a canvas: title, revision, widgets. No canvas id, no agents, no keys. <see cref="Live"/> is true
/// only when the operator turned the live stream on (ADR 0166 live share amendment); off, the field says nothing the old shape did not.
/// </summary>
public sealed record SharedCanvasResponse(string Title, int Rev, bool IncludesHtmlAndImages, IReadOnlyList<SharedCanvasWidgetResponse> Widgets,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Live = false);

/// <summary>
/// Read-only share links for canvases (ADR 0166 MR-D), the twin of ADR 0035's and ADR 0120's. The owner routes sit behind Easy
/// Auth and are scoped by <c>GetUserId()</c>. The public routes live under <c>/api/share/canvas/*</c>, inside the
/// <c>/api/share/*</c> wildcard Easy Auth already excludes, so they SELF-ENFORCE: the token is the only credential, the owner
/// and the canvas come from the DIRECTORY entry (never <c>GetUserId()</c>: there is no principal on an excluded path), and every
/// miss is a 404. html and image widgets are absent from the snapshot and their routes 404 unless the owner ticked the switch (D7).
///
/// <para>Like every canvas route the service is resolved through <see cref="IServiceProvider"/> (a host without canvases would
/// otherwise lose all routing, gotchas: route matcher); without it the public routes answer 404.</para>
/// </summary>
public static partial class AgentApi
{
    private static void MapCanvasSharingEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/canvases/{id}/share", GetCanvasShare);
        app.MapPut("/api/canvases/{id}/share", PutCanvasShare);
        app.MapPost("/api/canvases/{id}/share/rotate", RotateCanvasShare);
        app.MapDelete("/api/canvases/{id}/share", DeleteCanvasShare);

        // The literal "canvas" segment makes these distinct from /api/share/{token}: literals win over parameters, and a
        // conversation token resolves in another directory, so it finds nothing here (CanvasShareApiTests pins both ways).
        app.MapGet("/api/share/canvas/{token}", GetSharedCanvas);
        app.MapGet("/api/share/canvas/{token}/events", StreamSharedCanvasEvents);
        app.MapGet("/api/share/canvas/{token}/widgets/{widgetId}/content", GetSharedCanvasWidgetContent);
        app.MapGet("/api/share/canvas/{token}/widgets/{widgetId}/frame", GetSharedCanvasWidgetFrame);
        app.MapGet("/api/share/canvas/{token}/widgets/{widgetId}/image", GetSharedCanvasWidgetImage);
    }

    // ---- owner ----

    private static async Task<IResult> GetCanvasShare(string id, IServiceProvider services, HttpContext http)
        => services.GetService<CanvasService>() is not { } canvases
            ? CanvasUnavailable()
            : CanvasReply(await canvases.GetShareAsync(http.GetUserId(), id), link => ToShareResponse(http, link));

    private static async Task<IResult> PutCanvasShare(string id, CanvasShareRequest request, IServiceProvider services, HttpContext http)
    {
        if (services.GetService<CanvasService>() is not { } canvases)
        {
            return CanvasUnavailable();
        }

        var result = request.Enabled
            ? await canvases.EnableShareAsync(http.GetUserId(), id, request.IncludeHtmlAndImages)
            : await canvases.StopShareAsync(http.GetUserId(), id);
        return CanvasReply(result, link => ToShareResponse(http, link));
    }

    private static async Task<IResult> RotateCanvasShare(string id, IServiceProvider services, HttpContext http)
        => services.GetService<CanvasService>() is not { } canvases
            ? CanvasUnavailable()
            : CanvasReply(await canvases.RotateShareAsync(http.GetUserId(), id), link => ToShareResponse(http, link));

    private static async Task<IResult> DeleteCanvasShare(string id, IServiceProvider services, HttpContext http)
        => services.GetService<CanvasService>() is not { } canvases
            ? CanvasUnavailable()
            : CanvasEmpty(await canvases.StopShareAsync(http.GetUserId(), id));

    private static CanvasShareResponse ToShareResponse(HttpContext http, CanvasShareLink? link)
        => link is null
            ? new CanvasShareResponse(false, null, false)
            : new CanvasShareResponse(true, CanvasShareUrl(http, link.Token), link.IncludeHtmlAndImages);

    // The token rides the URL FRAGMENT (like ADR 0035/0120), so it stays out of the navigation access log and the Referer.
    private static string CanvasShareUrl(HttpContext http, string token)
        => $"{http.Request.Scheme}://{http.Request.Host}/shared/canvas.html#{token}";

    // ---- public ----

    /// <summary>The snapshot a viewer polls. One poll is counted and rate limited per token; every miss is a bare 404.</summary>
    private static async Task<IResult> GetSharedCanvas(string token, IServiceProvider services, HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (services.GetService<CanvasService>() is not { } canvases || await canvases.ResolveShareAsync(token) is not { } target)
        {
            return Results.NotFound();
        }

        CanvasMetrics.SharePoll();
        if (!services.GetRequiredService<CanvasShareLimiter>().TryAcquire(ShareToken.Hash(token)))
        {
            http.Response.Headers.RetryAfter = "15";
            return CanvasFailure(CanvasOutcome.RateLimited, "Too many requests. Wait a moment and try again.");
        }

        return Results.Json(ToSharedCanvasResponse(
            await canvases.ReadSharedSnapshotAsync(target), target.IncludeHtmlAndImages, CanvasShareLiveEnabled(services)));
    }

    private static async Task<IResult> GetSharedCanvasWidgetContent(string token, string widgetId, IServiceProvider services, HttpContext http)
    {
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.CacheControl = "no-store";
        if (services.GetService<CanvasService>() is not { } canvases || await canvases.ResolveShareAsync(token) is not { } target)
        {
            return Results.NotFound();
        }

        var result = await canvases.ReadWidgetContentAsync(target.UserId, CanvasService.SharedViewer(target.UserId), target.CanvasId, widgetId);
        // An html widget's source is never served here (its frame route is the only door, and only with the switch on).
        return result.Ok && IsShownToViewer(result.Data!.Widget.Kind, target.IncludeHtmlAndImages, allowHtml: false)
            ? Results.Text(result.Data.Content, "text/plain; charset=utf-8")
            : Results.NotFound();
    }

    private static async Task<IResult> GetSharedCanvasWidgetFrame(string token, string widgetId, IServiceProvider services, HttpContext http)
    {
        AddArtifactHeaders(http.Response);
        if (services.GetService<CanvasService>() is not { } canvases
            || await canvases.ResolveShareAsync(token) is not { IncludeHtmlAndImages: true } target)
        {
            return Results.NotFound();
        }

        return CanvasFrameResult(
            await canvases.ReadWidgetContentAsync(target.UserId, CanvasService.SharedViewer(target.UserId), target.CanvasId, widgetId), http);
    }

    private static async Task<IResult> GetSharedCanvasWidgetImage(string token, string widgetId, IServiceProvider services, HttpContext http)
    {
        AddCanvasImageHeaders(http.Response);
        if (services.GetService<CanvasService>() is not { } canvases
            || await canvases.ResolveShareAsync(token) is not { IncludeHtmlAndImages: true } target)
        {
            return Results.NotFound();
        }

        var result = await canvases.ReadWidgetImageAsync(target.UserId, CanvasService.SharedViewer(target.UserId), target.CanvasId, widgetId);
        return result.Ok ? Results.Bytes(result.Data!.Bytes, result.Data.ContentType) : Results.NotFound();
    }

    // ---- the public view of a canvas ----

    /// <summary>The name-based entry: an unparseable kind is never shown.</summary>
    private static bool IsShownToViewer(string kindName, bool includeHtmlAndImages, bool allowHtml = true)
        => CanvasWidgetKinds.TryParse(kindName, out var kind) && IsShown(kind, includeHtmlAndImages, allowHtml);

    /// <summary>
    /// Default-deny (ADR 0166 amendment): only the inert kinds named below are shown; html and image only when the owner ticked the
    /// switch; every other kind, including one added later, is hidden until it gets an arm here. Public only because this repo has no
    /// <c>InternalsVisibleTo</c>; <c>CanvasShareApiTests</c> pins every enum member to a row.
    /// </summary>
    public static bool IsShown(CanvasWidgetKind kind, bool includeHtmlAndImages, bool allowHtml = true)
        => kind switch
        {
            CanvasWidgetKind.Markdown or CanvasWidgetKind.Text or CanvasWidgetKind.Status or CanvasWidgetKind.Url
                or CanvasWidgetKind.Table or CanvasWidgetKind.Chart or CanvasWidgetKind.Diagram or CanvasWidgetKind.Metric
                or CanvasWidgetKind.Checklist or CanvasWidgetKind.Log or CanvasWidgetKind.Code => true,
            CanvasWidgetKind.Html => includeHtmlAndImages && allowHtml,
            CanvasWidgetKind.Image => includeHtmlAndImages,
            // A map is an image drawn by Google on the key of the owner: third-party content on the owner's bill, so the same switch (ADR 0167).
            CanvasWidgetKind.Map => includeHtmlAndImages,
            // A question is addressed to the owner and its answer goes back to an outside agent: it never appears on a public link, whatever
            // the switch says (ADR 0168). Explicit, not left to the default, so the intent is on the page.
            CanvasWidgetKind.Question => false,
            _ => false,
        };

    private static SharedCanvasResponse ToSharedCanvasResponse(CanvasSnapshot snapshot, bool includeHtmlAndImages, bool live = false)
        => new(
            snapshot.Title,
            snapshot.Rev,
            includeHtmlAndImages,
            [.. snapshot.Widgets
                .Where(w => IsShownToViewer(w.Kind, includeHtmlAndImages))
                .Select(SharedCanvasWidgetResponse.From)],
            live);
}
