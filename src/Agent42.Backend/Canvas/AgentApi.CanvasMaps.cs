using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// The map render routes (ADR 0167): the server draws a map widget with Google Static Maps and the owner's own key and streams the
/// image, so the key never reaches a browser. The owner route sits behind Easy Auth and is scoped by <c>GetUserId()</c>. The share route
/// lives inside the already-excluded <c>/api/share/*</c>, so it SELF-ENFORCES: the owner and canvas come from the directory entry,
/// every miss is a 404, it answers only with the owner's "include html and images" switch on (a third-party image on the owner's bill),
/// and it takes one slot of the per-token share window explicitly (the poll limiter does not cover this route by itself).
///
/// <para>The renderer is resolved through <see cref="IServiceProvider"/> (rule 7); a host without it answers 503. Status codes the page
/// reads: 409 no key, 422 widget no longer valid, 429 budget, 502 Google refused or sent a non-image.</para>
/// </summary>
public static partial class AgentApi
{
    private static void MapCanvasMapsEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/canvases/{id}/widgets/{widgetId}/map", GetCanvasWidgetMap);
        app.MapGet("/api/share/canvas/{token}/widgets/{widgetId}/map", GetSharedCanvasWidgetMap);
    }

    private static async Task<IResult> GetCanvasWidgetMap(string id, string widgetId, IServiceProvider services, HttpContext http)
    {
        AddCanvasImageHeaders(http.Response);
        if (services.GetService<CanvasService>() is not { } canvases || services.GetService<CanvasMapRenderer>() is not { } renderer)
        {
            return CanvasUnavailable();
        }

        var userId = http.GetUserId();
        var result = await canvases.ReadWidgetContentAsync(userId, CanvasOwner(http), id, widgetId);
        return await MapReply(result, userId, CanvasMapSource.Owner, renderer, http);
    }

    private static async Task<IResult> GetSharedCanvasWidgetMap(string token, string widgetId, IServiceProvider services, HttpContext http)
    {
        AddCanvasImageHeaders(http.Response);
        if (services.GetService<CanvasService>() is not { } canvases || services.GetService<CanvasMapRenderer>() is not { } renderer
            || await canvases.ResolveShareAsync(token) is not { IncludeHtmlAndImages: true } target)
        {
            return Results.NotFound();
        }

        // Shares the 60/minute per-token window with the snapshot polls (the poll limiter is called only by the snapshot route).
        if (!services.GetRequiredService<CanvasShareLimiter>().TryAcquire(ShareToken.Hash(token)))
        {
            http.Response.Headers.RetryAfter = "15";
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        var result = await canvases.ReadWidgetContentAsync(target.UserId, CanvasService.SharedViewer(target.UserId), target.CanvasId, widgetId);
        return result.Ok ? await MapReply(result, target.UserId, CanvasMapSource.Share, renderer, http) : Results.NotFound();
    }

    private static async Task<IResult> MapReply(
        CanvasResult<CanvasWidgetContent> widget, string userId, CanvasMapSource source, CanvasMapRenderer renderer, HttpContext http)
    {
        if (!widget.Ok)
        {
            return CanvasFailure(widget.Status, widget.Message);
        }

        if (!CanvasWidgetKinds.TryParse(widget.Data!.Widget.Kind, out var kind) || kind != CanvasWidgetKind.Map)
        {
            return CanvasFailure(CanvasOutcome.NotFound, CanvasMessages.WidgetNotFound);
        }

        var drawn = await renderer.RenderAsync(userId, widget.Data.Content, source, http.RequestAborted);
        return drawn.Ok
            ? Results.Bytes(drawn.Bytes!, drawn.ContentType)
            : Results.Text(drawn.Reason ?? "unavailable", "text/plain", statusCode: drawn.Status);
    }
}
