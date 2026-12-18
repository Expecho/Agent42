using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>A canvas in the owner's list. <see cref="RetentionDays"/> is 0 (off, the default) or an idle-retention preset.</summary>
public sealed record CanvasSummaryResponse(string Id, string Title, DateTimeOffset Created, int RetentionDays = 0);

public sealed record CanvasRetentionRequest(int Days);

/// <summary>
/// A widget's metadata. No blob key: content is fetched from <c>/widgets/{id}/content</c>. The last three are a question's state, expiry and
/// answer time (ADR 0168) and are absent for every other kind; never the answer text (the owner GET route serves that). The last two
/// are the widget's opt-in lifetime and the moment the expiry sweep removes it (ADR 0166 amendment, widget expiry): present only when a
/// lifetime is set, never on a question. The last three (ADR 0166 amendment, tags and times) are when the widget was added, when its content
/// last changed (a title edit, a move and a tag edit do not move it) and its tags; each is absent when unknown or empty. The last one is the
/// creator's display-only sub-actor under its key (ADR 0166 amendment); absent when none. Never an author id: ownership is the key's agent.
/// </summary>
public sealed record CanvasWidgetResponse(
    string Id, string Kind, string Title, string AuthorId, string AuthorName, string AuthorKind,
    int X, int Y, int W, int H, int Z, int Rev, int ContentBytes,
    string? QuestionState = null, DateTimeOffset? ExpiresUtc = null, DateTimeOffset? AnsweredUtc = null,
    int? ExpireAfterHours = null, DateTimeOffset? RemoveAfterUtc = null,
    DateTimeOffset? CreatedUtc = null, DateTimeOffset? UpdatedUtc = null, IReadOnlyList<string>? Tags = null, string? Actor = null);

/// <summary>One canvas with its widgets and revision (the same shape as the SSE <c>snapshot</c> event data).</summary>
public sealed record CanvasSnapshotResponse(string Id, string Title, DateTimeOffset Created, int Rev, IReadOnlyList<CanvasWidgetResponse> Widgets);

/// <summary>The result of a widget write: the canvas revision and the widget as stored (null for a remove).</summary>
public sealed record CanvasChangeResponse(int Rev, CanvasWidgetResponse? Widget);

/// <summary>A canvas agent. Never carries the key or its hash.</summary>
public sealed record CanvasAgentResponse(string Id, string Name, bool AllCanvases, IReadOnlyList<string> CanvasIds, bool CanCreate, DateTimeOffset Created);

/// <summary>The result of an agent save. <see cref="ApiKey"/> is the raw key, present only on mint and regenerate (shown once).</summary>
public sealed record CanvasAgentSaveResponse(CanvasAgentResponse Agent, string? ApiKey);

public sealed record CanvasTitleRequest(string? Title);

/// <summary>A widget patch: a title, a placement (any of x, y, w, h, z), a lifetime in hours (0 clears it) and/or tags (null leaves them, [] clears them).</summary>
public sealed record CanvasWidgetPatchRequest(string? Title, int? X, int? Y, int? W, int? H, int? Z, int? ExpireAfterHours = null, IReadOnlyList<string>? Tags = null);

public sealed record CanvasWidgetContentRequest(string? Content, int? ExpectedRev);

/// <summary>Lines to append to the end of a log widget.</summary>
public sealed record CanvasWidgetAppendRequest(string? Text);

public sealed record CanvasAgentRequest(string? Name, bool AllCanvases, List<string>? CanvasIds, bool CanCreate);

public sealed record CanvasErrorResponse(string Error);

/// <summary>One retained revision of a widget. No blob key and no way to name one: content is fetched by revision number.</summary>
public sealed record CanvasRevisionResponse(int Rev, int Bytes, DateTimeOffset WhenUtc, string AuthorName, string AuthorKind);

/// <summary>The owner page's usage meter: content bytes and canvas count against their caps.</summary>
public sealed record CanvasUsageResponse(long TotalBytes, long MaxBytes, int Canvases, int MaxCanvases);

/// <summary>
/// The owner API of the Canvas (plan-canvas S7): canvases, widgets, canvas agents and the live stream. Easy Auth default-deny
/// (not on <c>excludedPaths</c>, unlike <c>/api/canvas-mcp</c>); the user comes from <c>GetUserId()</c> and every write is an
/// <see cref="CanvasAuthorKind.Owner"/> write through <see cref="CanvasService"/>, which is the only writer. A canvas id of
/// another user is a 404 because the grains are keyed by the caller's own id.
///
/// <para>The service is resolved through <see cref="IServiceProvider"/> (the <c>/api/speech</c> pattern): <c>MapAgentApi</c>
/// infers every parameter up front, and a host without the canvas registrations would otherwise lose ALL routing. Without it
/// every route answers 503.</para>
/// </summary>
public static partial class AgentApi
{
    private static readonly TimeSpan CanvasSseKeepAlive = TimeSpan.FromSeconds(15);

    private static readonly JsonSerializerOptions CanvasSseJson = new(JsonSerializerDefaults.Web);

    private static void MapCanvasEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/canvases", ListCanvases);
        app.MapGet("/api/canvas-usage", GetCanvasUsage);
        app.MapPost("/api/canvases", CreateCanvas);
        app.MapGet("/api/canvases/{id}", GetCanvas);
        app.MapPatch("/api/canvases/{id}", RenameCanvas);
        app.MapDelete("/api/canvases/{id}", DeleteCanvas);
        app.MapPut("/api/canvases/{id}/retention", SetCanvasRetention);
        app.MapGet("/api/canvases/{id}/events", StreamCanvasEvents);
        app.MapGet("/api/canvases/{id}/widgets/{widgetId}/content", GetCanvasWidgetContent);
        app.MapGet("/api/canvases/{id}/widgets/{widgetId}/frame", GetCanvasWidgetFrame);
        app.MapGet("/api/canvases/{id}/widgets/{widgetId}/image", GetCanvasWidgetImage);
        app.MapPut("/api/canvases/{id}/widgets/{widgetId}/content", PutCanvasWidgetContent);
        app.MapPost("/api/canvases/{id}/widgets/{widgetId}/append", AppendCanvasWidget);
        app.MapPatch("/api/canvases/{id}/widgets/{widgetId}", PatchCanvasWidget);
        app.MapDelete("/api/canvases/{id}/widgets/{widgetId}", DeleteCanvasWidget);
        app.MapGet("/api/canvases/{id}/widgets/{widgetId}/history", GetCanvasWidgetHistory);
        app.MapGet("/api/canvases/{id}/widgets/{widgetId}/history/{rev:int}/content", GetCanvasRevisionContent);
        app.MapPost("/api/canvases/{id}/widgets/{widgetId}/history/{rev:int}/restore", RestoreCanvasRevision);

        app.MapGet("/api/canvas-agents", ListCanvasAgents);
        app.MapPost("/api/canvas-agents", CreateCanvasAgent);
        app.MapPatch("/api/canvas-agents/{id}", UpdateCanvasAgent);
        app.MapPost("/api/canvas-agents/{id}/regenerate-key", RegenerateCanvasAgentKey);
        app.MapDelete("/api/canvas-agents/{id}", DeleteCanvasAgent);
    }

    // ---- canvases ----

    private static async Task<IResult> ListCanvases(IServiceProvider services, HttpContext http)
        => services.GetService<CanvasService>() is not { } canvases
            ? CanvasUnavailable()
            : CanvasReply(
                await canvases.ListCanvasesAsync(http.GetUserId(), CanvasOwner(http)),
                list => list.Select(c => new CanvasSummaryResponse(c.Id, c.Title, c.Created, c.RetentionDays)).ToList());

    private static async Task<IResult> GetCanvasUsage(IServiceProvider services, HttpContext http)
        => services.GetService<CanvasService>() is not { } canvases
            ? CanvasUnavailable()
            : CanvasReply(
                await canvases.GetUsageAsync(http.GetUserId()),
                u => new CanvasUsageResponse(u.TotalBytes, u.MaxBytes, u.Canvases, u.MaxCanvases));

    private static async Task<IResult> CreateCanvas(CanvasTitleRequest request, IServiceProvider services, HttpContext http)
        => services.GetService<CanvasService>() is not { } canvases
            ? CanvasUnavailable()
            : CanvasReply(
                await canvases.CreateCanvasAsync(http.GetUserId(), CanvasOwner(http), request.Title),
                c => new CanvasSummaryResponse(c.Id, c.Title, c.Created),
                StatusCodes.Status201Created);

    private static async Task<IResult> GetCanvas(string id, IServiceProvider services, HttpContext http)
        => services.GetService<CanvasService>() is not { } canvases
            ? CanvasUnavailable()
            : CanvasReply(await canvases.GetCanvasAsync(http.GetUserId(), CanvasOwner(http), id), s => ToCanvasResponse(id, s));

    private static async Task<IResult> RenameCanvas(string id, CanvasTitleRequest request, IServiceProvider services, HttpContext http)
        => services.GetService<CanvasService>() is not { } canvases
            ? CanvasUnavailable()
            : CanvasReply(
                await canvases.RenameCanvasAsync(http.GetUserId(), CanvasOwner(http), id, request.Title),
                change => new CanvasChangeResponse(change.Rev, null));

    private static async Task<IResult> DeleteCanvas(string id, IServiceProvider services, HttpContext http)
        => services.GetService<CanvasService>() is not { } canvases
            ? CanvasUnavailable()
            : CanvasEmpty(await canvases.DeleteCanvasAsync(http.GetUserId(), CanvasOwner(http), id));

    private static async Task<IResult> SetCanvasRetention(string id, CanvasRetentionRequest request, IServiceProvider services, HttpContext http)
        => services.GetService<CanvasService>() is not { } canvases
            ? CanvasUnavailable()
            : CanvasReply(
                await canvases.SetRetentionAsync(http.GetUserId(), CanvasOwner(http), id, request.Days),
                c => new CanvasSummaryResponse(c.Id, c.Title, c.Created, c.RetentionDays));

    // ---- widgets ----

    private static async Task<IResult> GetCanvasWidgetContent(string id, string widgetId, IServiceProvider services, HttpContext http)
    {
        if (services.GetService<CanvasService>() is not { } canvases)
        {
            return CanvasUnavailable();
        }

        var result = await canvases.ReadWidgetContentAsync(http.GetUserId(), CanvasOwner(http), id, widgetId);
        // Agent-authored text on our own origin: nosniff keeps a sniffing client from rendering it (html widgets exist).
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return result.Ok
            ? Results.Text(result.Data!.Content, "text/plain; charset=utf-8")
            : CanvasFailure(result.Status, result.Message);
    }

    /// <summary>
    /// An html widget as a page for the sandboxed iframe (plan-canvas S9). It reuses the artifact headers VERBATIM
    /// (<see cref="AddArtifactHeaders"/>: <see cref="ArtifactCsp"/>, nosniff, no-referrer, <c>private, no-store</c>) and
    /// <see cref="ArtifactTheme"/>, so a canvas widget is contained exactly like an artifact (ADR 0084): the response header
    /// is the safety, the iframe attribute a second layer. The headers go on every response from this route, failures included.
    /// A widget that is not html, or not the caller's, is a 404.
    /// </summary>
    private static async Task<IResult> GetCanvasWidgetFrame(string id, string widgetId, IServiceProvider services, HttpContext http)
    {
        AddArtifactHeaders(http.Response);
        if (services.GetService<CanvasService>() is not { } canvases)
        {
            return CanvasUnavailable();
        }

        return CanvasFrameResult(await canvases.ReadWidgetContentAsync(http.GetUserId(), CanvasOwner(http), id, widgetId), http);
    }

    /// <summary>The page of an html widget (the owner route and the public share route both end here), or a 404 for any other kind.</summary>
    private static IResult CanvasFrameResult(CanvasResult<CanvasWidgetContent> result, HttpContext http)
    {
        if (!result.Ok || !CanvasWidgetKinds.TryParse(result.Data!.Widget.Kind, out var kind) || kind != CanvasWidgetKind.Html)
        {
            return CanvasFailure(CanvasOutcome.NotFound, CanvasMessages.WidgetNotFound);
        }

        return Results.Text(
            ArtifactTheme.Apply(result.Data.Content, http.Request.Query["theme"], http.Request.Query["palette"]),
            "text/html; charset=utf-8");
    }

    /// <summary>The headers of every image response, failures included (the owner route and the public share route).</summary>
    private static void AddCanvasImageHeaders(HttpResponse response)
    {
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.CacheControl = "private, no-store";
        response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
    }

    /// <summary>
    /// The bytes of an UPLOADED image widget, with the content type sniffed from them (never one the client sent), nosniff and
    /// <c>private, no-store</c>. A url image, any other kind, another canvas or another user is a 404. The CSP is belt and braces
    /// should the response ever be opened as a top-level document.
    /// </summary>
    private static async Task<IResult> GetCanvasWidgetImage(string id, string widgetId, IServiceProvider services, HttpContext http)
    {
        AddCanvasImageHeaders(http.Response);
        if (services.GetService<CanvasService>() is not { } canvases)
        {
            return CanvasUnavailable();
        }

        var result = await canvases.ReadWidgetImageAsync(http.GetUserId(), CanvasOwner(http), id, widgetId);
        return result.Ok
            ? Results.Bytes(result.Data!.Bytes, result.Data.ContentType)
            : CanvasFailure(result.Status, result.Message);
    }

    private static async Task<IResult> PutCanvasWidgetContent(
        string id, string widgetId, CanvasWidgetContentRequest request, IServiceProvider services, HttpContext http)
        => services.GetService<CanvasService>() is not { } canvases
            ? CanvasUnavailable()
            : CanvasReply(
                await canvases.UpdateWidgetAsync(http.GetUserId(), CanvasOwner(http), id, widgetId, null, request.Content ?? "", request.ExpectedRev),
                ToChangeResponse);

    private static async Task<IResult> AppendCanvasWidget(
        string id, string widgetId, CanvasWidgetAppendRequest request, IServiceProvider services, HttpContext http)
        => services.GetService<CanvasService>() is not { } canvases
            ? CanvasUnavailable()
            : CanvasReply(
                await canvases.AppendWidgetAsync(http.GetUserId(), CanvasOwner(http), id, widgetId, request.Text ?? ""),
                ToChangeResponse);

    private static async Task<IResult> PatchCanvasWidget(
        string id, string widgetId, CanvasWidgetPatchRequest request, IServiceProvider services, HttpContext http)
    {
        if (services.GetService<CanvasService>() is not { } canvases)
        {
            return CanvasUnavailable();
        }

        var placement = new CanvasPlacement { X = request.X, Y = request.Y, W = request.W, H = request.H, Z = request.Z };
        var moves = placement.X is not null || placement.Y is not null || placement.W is not null || placement.H is not null || placement.Z is not null;
        if (!moves && request.Title is null && request.ExpireAfterHours is null && request.Tags is null)
        {
            return CanvasFailure(CanvasOutcome.Invalid, "Nothing to change: give a title, a position, a size, a stack order, expireAfterHours or tags.");
        }

        var userId = http.GetUserId();
        var owner = CanvasOwner(http);
        CanvasResult<CanvasChange>? result = null;
        if (moves)
        {
            result = await canvases.MoveWidgetAsync(userId, owner, id, widgetId, placement);
        }

        if ((result is null || result.Ok) && request.Title is not null)
        {
            result = await canvases.UpdateWidgetAsync(userId, owner, id, widgetId, request.Title, null);
        }

        // The lifetime is its own operation (an update with no title or content is refused), the third independent step of this handler.
        if ((result is null || result.Ok) && request.ExpireAfterHours is { } hours)
        {
            result = await canvases.SetWidgetExpiryAsync(userId, owner, id, widgetId, hours);
        }

        // Tags are the fourth independent step (the owner's edit wins over later agent writes, ADR 0166 amendment).
        if ((result is null || result.Ok) && request.Tags is { } tags)
        {
            result = await canvases.SetWidgetTagsAsync(userId, owner, id, widgetId, tags);
        }

        return CanvasReply(result!, ToChangeResponse);
    }

    private static async Task<IResult> DeleteCanvasWidget(string id, string widgetId, IServiceProvider services, HttpContext http)
        => services.GetService<CanvasService>() is not { } canvases
            ? CanvasUnavailable()
            : CanvasReply(await canvases.RemoveWidgetAsync(http.GetUserId(), CanvasOwner(http), id, widgetId), ToChangeResponse);

    // ---- history (owner only; the share viewer and the public routes never expose it) ----

    private static async Task<IResult> GetCanvasWidgetHistory(string id, string widgetId, IServiceProvider services, HttpContext http)
        => services.GetService<CanvasService>() is not { } canvases
            ? CanvasUnavailable()
            : CanvasReply(
                await canvases.ListHistoryAsync(http.GetUserId(), CanvasOwner(http), id, widgetId),
                list => list.Select(r => new CanvasRevisionResponse(r.Rev, r.Bytes, r.WhenUtc, r.AuthorName, r.AuthorKind)).ToList());

    /// <summary>
    /// A retained revision as <c>text/plain</c> with nosniff, like the live content route (html widgets exist). An uploaded-image
    /// revision is a 404 here: the page lists it without a preview, and restoring it still works.
    /// </summary>
    private static async Task<IResult> GetCanvasRevisionContent(string id, string widgetId, int rev, IServiceProvider services, HttpContext http)
    {
        if (services.GetService<CanvasService>() is not { } canvases)
        {
            return CanvasUnavailable();
        }

        var result = await canvases.ReadRevisionContentAsync(http.GetUserId(), CanvasOwner(http), id, widgetId, rev);
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return result.Ok ? Results.Text(result.Data!, "text/plain; charset=utf-8") : CanvasFailure(result.Status, result.Message);
    }

    private static async Task<IResult> RestoreCanvasRevision(string id, string widgetId, int rev, IServiceProvider services, HttpContext http)
        => services.GetService<CanvasService>() is not { } canvases
            ? CanvasUnavailable()
            : CanvasReply(await canvases.RestoreRevisionAsync(http.GetUserId(), CanvasOwner(http), id, widgetId, rev), ToChangeResponse);

    // ---- live stream (K9) ----

    /// <summary>
    /// Server-sent events, snapshot then live. Events are named: <c>snapshot</c> (data: the canvas, with <c>rev</c>), then
    /// <c>widget-added</c> / <c>widget-updated</c> / <c>widget-moved</c> (<c>{rev, widget}</c>), <c>widget-removed</c>
    /// (<c>{rev, widgetId}</c>), <c>canvas-renamed</c> (<c>{rev, title}</c>) and <c>canvas-deleted</c> (<c>{rev}</c>, the stream
    /// ends). A client drops any delta whose <c>rev</c> is at or below the snapshot's. <c>resnapshot</c> means the client fell
    /// behind: the stream ends and it must reconnect. A comment line every 15 s keeps the ingress from dropping an idle stream.
    /// </summary>
    private static async Task StreamCanvasEvents(string id, IServiceProvider services, HttpContext http, CancellationToken ct)
    {
        if (services.GetService<CanvasService>() is not { } canvases)
        {
            await CanvasUnavailable().ExecuteAsync(http);
            return;
        }

        var result = await canvases.SubscribeAsync(http.GetUserId(), CanvasOwner(http), id, ct);
        if (!result.Ok)
        {
            // A cap on live views is a "slow down" (429); every other refusal maps as it does elsewhere.
            var status = result.Status == CanvasOutcome.LimitReached ? CanvasOutcome.RateLimited : result.Status;
            await CanvasFailure(status, result.Message).ExecuteAsync(http);
            return;
        }

        // An owner may subscribe to ANY id (the grains are keyed by the caller's own id), so an id that names no canvas of
        // theirs (another user's, a deleted one) arrives as an empty snapshot: refuse it before the stream starts.
        await using var subscription = result.Data!;
        if (!subscription.Snapshot.Exists)
        {
            await CanvasFailure(CanvasOutcome.NotFound, CanvasMessages.CanvasNotFound).ExecuteAsync(http);
            return;
        }

        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        await http.Response.Body.FlushAsync(ct);
        await WriteCanvasStreamAsync(http.Response, id, subscription.ReadAsync(ct), CanvasSseKeepAlive, ct);
    }

    private static async Task WriteCanvasStreamAsync(
        HttpResponse response, string canvasId, IAsyncEnumerable<CanvasStreamItem> items, TimeSpan keepAlive, CancellationToken ct)
    {
        var enumerator = items.GetAsyncEnumerator(ct);
        var next = enumerator.MoveNextAsync().AsTask();
        var tick = Task.Delay(keepAlive, ct);
        try
        {
            while (true)
            {
                if (await Task.WhenAny(next, tick) == tick)
                {
                    await tick;
                    await response.WriteAsync(": keep-alive\n\n", ct);
                    await response.Body.FlushAsync(ct);
                    tick = Task.Delay(keepAlive, ct);
                    continue;
                }

                if (!await next)
                {
                    return;
                }

                var (name, data) = CanvasSseFrame(canvasId, enumerator.Current);
                await response.WriteAsync($"event: {name}\ndata: {data}\n\n", ct);
                await response.Body.FlushAsync(ct);
                next = enumerator.MoveNextAsync().AsTask();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The browser went away.
        }
        finally
        {
            await next.ContinueWith(_ => { }, TaskScheduler.Default);
            await enumerator.DisposeAsync();
        }
    }

    private static (string Name, string Data) CanvasSseFrame(string canvasId, CanvasStreamItem item)
    {
        if (item.Kind == CanvasStreamItemKind.Snapshot)
        {
            return ("snapshot", JsonSerializer.Serialize(ToCanvasResponse(canvasId, item.Snapshot!), CanvasSseJson));
        }

        if (item.Kind == CanvasStreamItemKind.Resnapshot)
        {
            return ("resnapshot", "{}");
        }

        var change = item.Event!;
        object payload = change.Type switch
        {
            CanvasEventTypes.WidgetRemoved => new { rev = change.Rev, widgetId = change.WidgetId },
            CanvasEventTypes.CanvasRenamed => new { rev = change.Rev, title = change.Title },
            CanvasEventTypes.CanvasDeleted => new { rev = change.Rev },
            _ => new { rev = change.Rev, widget = change.Widget is null ? null : ToWidgetResponse(change.Widget) },
        };
        return (change.Type, JsonSerializer.Serialize(payload, CanvasSseJson));
    }

    // ---- canvas agents ----

    private static async Task<IResult> ListCanvasAgents(IServiceProvider services, HttpContext http)
    {
        if (services.GetService<ICanvasGrains>() is not { } grains)
        {
            return CanvasUnavailable();
        }

        var agents = await grains.Agents(http.GetUserId()).ListAsync();
        return Results.Json(agents.Select(ToAgentResponse).ToList());
    }

    private static async Task<IResult> CreateCanvasAgent(CanvasAgentRequest request, IServiceProvider services, HttpContext http)
        => services.GetService<ICanvasGrains>() is not { } grains
            ? CanvasUnavailable()
            : CanvasAgentReply(await grains.Agents(http.GetUserId()).MintAsync(ToAgentSpec(request)), StatusCodes.Status201Created);

    private static async Task<IResult> UpdateCanvasAgent(string id, CanvasAgentRequest request, IServiceProvider services, HttpContext http)
        => services.GetService<ICanvasGrains>() is not { } grains
            ? CanvasUnavailable()
            : CanvasAgentReply(await grains.Agents(http.GetUserId()).UpdateAsync(id, ToAgentSpec(request)));

    private static async Task<IResult> RegenerateCanvasAgentKey(string id, IServiceProvider services, HttpContext http)
        => services.GetService<ICanvasGrains>() is not { } grains
            ? CanvasUnavailable()
            : CanvasAgentReply(await grains.Agents(http.GetUserId()).RegenerateKeyAsync(id));

    private static async Task<IResult> DeleteCanvasAgent(string id, IServiceProvider services, HttpContext http)
    {
        if (services.GetService<ICanvasGrains>() is not { } grains)
        {
            return CanvasUnavailable();
        }

        await grains.Agents(http.GetUserId()).DeleteAsync(id);
        return Results.NoContent();
    }

    private static IResult CanvasAgentReply(CanvasAgentSaveResult result, int status = StatusCodes.Status200OK)
    {
        if (result.Agent is null)
        {
            var unknown = result.Error?.StartsWith("Unknown", StringComparison.Ordinal) == true;
            return CanvasFailure(unknown ? CanvasOutcome.NotFound : CanvasOutcome.Invalid, result.Error ?? "The agent was not saved.");
        }

        return Results.Json(new CanvasAgentSaveResponse(ToAgentResponse(result.Agent), result.RawKey), statusCode: status);
    }

    private static CanvasAgentSpec ToAgentSpec(CanvasAgentRequest request)
        => new() { Name = request.Name ?? "", AllCanvases = request.AllCanvases, CanvasIds = request.CanvasIds ?? [], CanCreate = request.CanCreate };

    private static CanvasAgentResponse ToAgentResponse(CanvasAgent a)
        => new(a.Id, a.Name, a.AllCanvases, [.. a.CanvasIds], a.CanCreate, a.Created);

    // ---- shared mapping ----

    private static CanvasAuthor CanvasOwner(HttpContext http)
    {
        var name = http.Request.Headers.GetUserTelemetryContext(null).FullName;
        return new CanvasAuthor(http.GetUserId(), string.IsNullOrWhiteSpace(name) ? "Owner" : name.Trim(), CanvasAuthorKind.Owner);
    }

    private static CanvasWidgetResponse ToWidgetResponse(CanvasWidgetRecord w)
        => WithTagsAndTimes(w, ToWidgetCore(w));

    private static CanvasWidgetResponse WithTagsAndTimes(CanvasWidgetRecord w, CanvasWidgetResponse response)
        => response with
        {
            CreatedUtc = w.CreatedUtc == default ? null : w.CreatedUtc,
            UpdatedUtc = w.ContentWhenUtc == default ? null : w.ContentWhenUtc,
            Tags = w.Tags.Count == 0 ? null : [.. w.Tags],
            Actor = w.Actor.Length == 0 ? null : w.Actor,
        };

    private static CanvasWidgetResponse ToWidgetCore(CanvasWidgetRecord w)
        => w.ExpiresUtc == default
            ? new(w.Id, w.Kind, w.Title, w.AuthorId, w.AuthorName, w.AuthorKind, w.X, w.Y, w.W, w.H, w.Z, w.Rev, w.ContentBytes,
                ExpireAfterHours: w.ExpireAfterHours > 0 ? w.ExpireAfterHours : null, RemoveAfterUtc: w.RemoveAfterUtc == default ? null : w.RemoveAfterUtc)
            : new(w.Id, w.Kind, w.Title, w.AuthorId, w.AuthorName, w.AuthorKind, w.X, w.Y, w.W, w.H, w.Z, w.Rev, w.ContentBytes,
                CanvasQuestionStates.Of(w, TimeProvider.System.GetUtcNow()), w.ExpiresUtc, w.AnsweredUtc == default ? null : w.AnsweredUtc);

    private static CanvasSnapshotResponse ToCanvasResponse(string id, CanvasSnapshot s)
        => new(id, s.Title, s.Created, s.Rev, [.. s.Widgets.Select(ToWidgetResponse)]);

    private static CanvasChangeResponse ToChangeResponse(CanvasChange change)
        => new(change.Rev, change.Widget is null ? null : ToWidgetResponse(change.Widget));

    private static IResult CanvasReply<T, TOut>(CanvasResult<T> result, Func<T, TOut> map, int status = StatusCodes.Status200OK)
        => result.Ok ? Results.Json(map(result.Data!), statusCode: status) : CanvasFailure(result.Status, result.Message);

    private static IResult CanvasEmpty<T>(CanvasResult<T> result)
        => result.Ok ? Results.NoContent() : CanvasFailure(result.Status, result.Message);

    private static IResult CanvasUnavailable()
        => CanvasFailure(CanvasOutcome.Unavailable, "Canvases are not available on this host.");

    /// <summary>The one outcome-to-status table: NotFound 404, Forbidden 403, Invalid 400, LimitReached 409, RateLimited 429, Conflict 409, Unavailable 503.</summary>
    private static IResult CanvasFailure(CanvasOutcome outcome, string message)
    {
        var status = outcome switch
        {
            CanvasOutcome.NotFound => StatusCodes.Status404NotFound,
            CanvasOutcome.Forbidden => StatusCodes.Status403Forbidden,
            CanvasOutcome.Invalid => StatusCodes.Status400BadRequest,
            CanvasOutcome.LimitReached => StatusCodes.Status409Conflict,
            CanvasOutcome.RateLimited => StatusCodes.Status429TooManyRequests,
            CanvasOutcome.Conflict => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status503ServiceUnavailable,
        };
        return Results.Json(new CanvasErrorResponse(message), statusCode: status);
    }
}
