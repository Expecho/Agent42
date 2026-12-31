using System.ComponentModel;
using System.Text.Json;
using Agent42.Agents;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agent42.Backend;

/// <summary>
/// The tool surface of <c>/api/canvas-mcp</c> (plan-canvas S6). Thin by design: every rule lives in <see cref="CanvasService"/> and
/// the credential in <see cref="CanvasMcpKeyGate"/>. The descriptions are the shared <see cref="CanvasToolDescriptions"/> constants
/// (the contract the calling model reads, rule 11).
///
/// <para><b>The author is the key's agent, never an argument</b>: every method builds its <see cref="CanvasAuthor"/> from the caller
/// the gate published, so no parameter can name one. Refusals come back in band as <c>IsError</c> results carrying the service's
/// message, which is identical for an unknown canvas and one the agent may not see.</para>
///
/// <para><b>Dependencies are resolved lazily from the request's services</b> (not as method parameters): this type is registered by
/// <c>AddAgentMcpServer</c> in every host that serves the agent MCP, including test hosts with no <see cref="CanvasService"/>, and a
/// service parameter the container cannot see would be read as a tool argument. It is only ever listed on
/// <see cref="CanvasMcpLimits.RoutePrefix"/> (see <see cref="McpSurfaceScope"/>).</para>
/// </summary>
[McpServerToolType]
public sealed class CanvasMcpTools(IHttpContextAccessor http)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [McpServerTool(Name = CanvasToolDescriptions.ListName)]
    [Description(CanvasToolDescriptions.CanvasList)]
    public async Task<CallToolResult> ListAsync()
    {
        var (caller, service) = Resolve(http);
        var result = await service.ListCanvasesAsync(caller.UserId, caller.Author);
        return result.Ok
            ? Reply(new { canvases = result.Data!.Select(c => new { canvasId = c.Id, title = c.Title, url = CanvasUrl(http, c.Id) }) })
            : Refuse(result.Message);
    }

    [McpServerTool(Name = CanvasToolDescriptions.GetName)]
    [Description(CanvasToolDescriptions.CanvasGet)]
    public async Task<CallToolResult> GetAsync(
        [Description("The canvasId from canvas_list or canvas_create.")] string canvasId,
        [Description("Optional: only widgets carrying ANY of these tags (normalised like canvas_set_widget_tags; an invalid tag is refused).")] string[]? tags = null)
    {
        var (caller, service) = Resolve(http);
        var filter = CanvasTags.Normalize(tags, out var tagRefusal);
        if (filter is null)
        {
            return Refuse(tagRefusal!);
        }

        var result = await service.GetCanvasAsync(caller.UserId, caller.Author, canvasId);
        if (!result.Ok)
        {
            return Refuse(result.Message);
        }

        var snapshot = result.Data!;
        var widgets = new List<object>();
        foreach (var widget in snapshot.Widgets.Where(w => filter.Count == 0 || w.Tags.Exists(filter.Contains)))
        {
            var content = await service.ReadWidgetContentAsync(caller.UserId, caller.Author, canvasId, widget.Id);
            widgets.Add(WidgetView(widget, content.Ok ? content.Data!.Content : null));
        }

        return Reply(new { canvasId, title = snapshot.Title, rev = snapshot.Rev, url = CanvasUrl(http, canvasId), widgets });
    }

    [McpServerTool(Name = CanvasToolDescriptions.CreateName)]
    [Description(CanvasToolDescriptions.CanvasCreate)]
    public async Task<CallToolResult> CreateAsync(
        [Description("The canvas title, at most 100 characters.")] string title)
    {
        var (caller, service) = Resolve(http);
        var result = await service.CreateCanvasAsync(caller.UserId, caller.Author, title);
        return result.Ok
            ? Reply(new { canvasId = result.Data!.Id, title = result.Data.Title, url = CanvasUrl(http, result.Data.Id) })
            : Refuse(result.Message);
    }

    [McpServerTool(Name = CanvasToolDescriptions.AddWidgetName)]
    [Description(CanvasToolDescriptions.CanvasAddWidget)]
    public async Task<CallToolResult> AddWidgetAsync(
        [Description("The canvas to add the widget to.")] string canvasId,
        [Description("markdown, text, status, url, table, chart, diagram, metric, checklist, log, code, map, question, image or html.")] string kind,
        [Description("The widget title, at most 100 characters.")] string title,
        [Description("The widget content: a string whose shape depends on kind (see the tool description). Omit for an uploaded image (give imageBase64 instead).")] string? content = null,
        [Description("An image widget only: the image file as base64 (PNG, JPEG, GIF or WebP, at most 1 MB). Instead of content, never both.")] string? imageBase64 = null,
        [Description("Optional grid column; may be negative. Omit x and y to auto-place (flows in columns 0-11).")] int? x = null,
        [Description("Optional grid row; may be negative. Omit x and y to auto-place.")] int? y = null,
        [Description("Optional width in grid units (1-60).")] int? w = null,
        [Description("Optional height in grid units (1-60).")] int? h = null,
        [Description(CanvasToolDescriptions.ExpireAfterHoursArg)] int expireAfterHours = 0,
        [Description(CanvasToolDescriptions.ActorArg)] string? actor = null)
    {
        var (caller, service) = Resolve(http);
        if (caller.AuthorFor(actor, out var refusal) is not { } author)
        {
            return Refuse(refusal!);
        }

        var result = await service.AddWidgetAsync(
            caller.UserId, author, canvasId, kind, title, content, Placement(x, y, w, h), imageBase64, expireAfterHours);
        return Written(http, canvasId, result);
    }

    [McpServerTool(Name = CanvasToolDescriptions.SetWidgetExpiryName)]
    [Description(CanvasToolDescriptions.CanvasSetWidgetExpiry)]
    public async Task<CallToolResult> SetWidgetExpiryAsync(
        [Description("The canvas the widget is on.")] string canvasId,
        [Description("The widgetId of a widget you created.")] string widgetId,
        [Description("Hours until removal (1 to 8760), counted from now and from each later content write; 0 clears it.")] int expireAfterHours)
    {
        var (caller, service) = Resolve(http);
        return Written(http, canvasId, await service.SetWidgetExpiryAsync(caller.UserId, caller.Author, canvasId, widgetId, expireAfterHours));
    }

    [McpServerTool(Name = CanvasToolDescriptions.SetWidgetTagsName)]
    [Description(CanvasToolDescriptions.CanvasSetWidgetTags)]
    public async Task<CallToolResult> SetWidgetTagsAsync(
        [Description("The canvas the widget is on.")] string canvasId,
        [Description("The widgetId of a widget you created.")] string widgetId,
        [Description("The complete tag list; [] clears. " + CanvasToolDescriptions.TagsArg)] string[] tags)
    {
        var (caller, service) = Resolve(http);
        return Written(http, canvasId, await service.SetWidgetTagsAsync(caller.UserId, caller.Author, canvasId, widgetId, tags));
    }

    [McpServerTool(Name = CanvasToolDescriptions.UpdateWidgetName)]
    [Description(CanvasToolDescriptions.CanvasUpdateWidget)]
    public async Task<CallToolResult> UpdateWidgetAsync(
        [Description("The canvas the widget is on.")] string canvasId,
        [Description("The widgetId to change.")] string widgetId,
        [Description("The complete new content, same shape as canvas_add_widget. Omit to keep the content.")] string? content = null,
        [Description("A new title. Omit to keep it.")] string? title = null,
        [Description("The widget revision you read. If the widget changed since, the call is refused.")] int? expectedRev = null,
        [Description("Optional new grid column; may be negative.")] int? x = null,
        [Description("Optional new grid row; may be negative.")] int? y = null,
        [Description("Optional new width in grid units (1-60).")] int? w = null,
        [Description("Optional new height in grid units (1-60).")] int? h = null,
        [Description("An image widget only: a replacement image as base64 (PNG, JPEG, GIF or WebP, at most 1 MB). Instead of content.")] string? imageBase64 = null,
        [Description(CanvasToolDescriptions.ActorArg)] string? actor = null)
    {
        var (caller, service) = Resolve(http);
        if (caller.AuthorFor(actor, out var refusal) is not { } author)
        {
            return Refuse(refusal!);
        }

        var placement = Placement(x, y, w, h);
        CanvasResult<CanvasChange>? result = null;

        if (content is not null || title is not null || imageBase64 is not null || placement is null)
        {
            result = await service.UpdateWidgetAsync(caller.UserId, author, canvasId, widgetId, title, content, expectedRev, imageBase64);
            if (!result.Ok)
            {
                return Refuse(result.Message);
            }
        }

        if (placement is not null)
        {
            result = await service.MoveWidgetAsync(caller.UserId, author, canvasId, widgetId, placement);
        }

        return Written(http, canvasId, result!);
    }

    [McpServerTool(Name = CanvasToolDescriptions.AppendWidgetName)]
    [Description(CanvasToolDescriptions.CanvasAppendWidget)]
    public async Task<CallToolResult> AppendWidgetAsync(
        [Description("The canvas the log widget is on.")] string canvasId,
        [Description("The widgetId of a log widget you created.")] string widgetId,
        [Description("The new lines to add at the end, one entry per line.")] string text,
        [Description(CanvasToolDescriptions.ActorArg)] string? actor = null)
    {
        var (caller, service) = Resolve(http);
        if (caller.AuthorFor(actor, out var refusal) is not { } author)
        {
            return Refuse(refusal!);
        }

        return Written(http, canvasId, await service.AppendWidgetAsync(caller.UserId, author, canvasId, widgetId, text));
    }

    [McpServerTool(Name = CanvasToolDescriptions.RetireActorName)]
    [Description(CanvasToolDescriptions.CanvasRetireActor)]
    public CallToolResult RetireActor([Description("The actor label you used on your writes.")] string actor)
    {
        var caller = ResolveCaller(http);
        var label = CanvasActors.Normalize(actor, out var refusal);
        if (label is null)
        {
            return Refuse(refusal!);
        }

        if (label.Length == 0)
        {
            return Refuse("Say which actor to retire.");
        }

        // Presence only: no canvas, widget or limiter is touched. A retire for an actor the office is not showing is dropped by the hub.
        try
        {
            http.HttpContext!.RequestServices.GetService<IOfficeActivity>()?.Report(caller.UserId,
                new OfficeSignal(OfficeIds.CanvasActor(caller.Agent.Id, label), OfficeAvatarKinds.CanvasActor, $"{caller.Agent.Name} / {label}",
                    OfficeStates.Done, OfficeStations.Desk, Parent: OfficeIds.CanvasAgent(caller.Agent.Id)));
        }
        catch (Exception)
        {
            // Never a failure of the call: the office is a view.
        }

        return Reply(new { retired = label });
    }

    [McpServerTool(Name = CanvasToolDescriptions.GetAnswerName)]
    [Description(CanvasToolDescriptions.CanvasGetAnswer)]
    public async Task<CallToolResult> GetAnswerAsync(
        [Description("The canvas the question is on.")] string canvasId,
        [Description("The widgetId of a question you created.")] string widgetId,
        CancellationToken cancellationToken,
        [Description("Seconds to wait for the owner, 0 to 30 (default 0: answer at once).")] int waitSeconds = 0)
    {
        var (caller, service) = Resolve(http);
        var result = await service.WaitForAnswerAsync(caller.UserId, caller.Author, canvasId, widgetId, waitSeconds, cancellationToken);
        if (!result.Ok)
        {
            return Refuse(result.Message);
        }

        var a = result.Data!;
        return Reply(new
        {
            status = a.Status,
            answer = a.AnswerJson is null ? null : FrameAnswer(a.AnswerJson),
            answeredRev = a.AnsweredRev == 0 ? (int?)null : a.AnsweredRev,
            answeredAt = a.AnsweredUtc,
        });
    }

    /// <summary>
    /// The owner's answer as data: wrapped in tags the model is told to treat as the reply to ITS question, with any closing tag inside
    /// the text defanged (<c>&lt;/canvas-answer&gt;</c> becomes <c>&amp;lt;/canvas-answer&gt;</c>), so nothing in it can end the frame early.
    /// </summary>
    public static string FrameAnswer(string answerJson)
        => "<canvas-answer>" + System.Text.RegularExpressions.Regex.Replace(answerJson, "</canvas-answer", "&lt;/canvas-answer", System.Text.RegularExpressions.RegexOptions.IgnoreCase) + "</canvas-answer>";

    [McpServerTool(Name = CanvasToolDescriptions.RemoveWidgetName)]
    [Description(CanvasToolDescriptions.CanvasRemoveWidget)]
    public async Task<CallToolResult> RemoveWidgetAsync(
        [Description("The canvas the widget is on.")] string canvasId,
        [Description("The widgetId to remove.")] string widgetId)
    {
        var (caller, service) = Resolve(http);
        var result = await service.RemoveWidgetAsync(caller.UserId, caller.Author, canvasId, widgetId);
        return result.Ok
            ? Reply(new { widgetId, removed = true, canvasRev = result.Data!.Rev, url = CanvasUrl(http, canvasId) })
            : Refuse(result.Message);
    }

    /// <summary>The caller the gate resolved and the service. A missing caller is a wiring fault (defence in depth), not a refusal.</summary>
    private static (CanvasMcpCaller Caller, CanvasService Service) Resolve(IHttpContextAccessor http)
        => (ResolveCaller(http), http.HttpContext!.RequestServices.GetRequiredService<CanvasService>());

    internal static CanvasMcpCaller ResolveCaller(IHttpContextAccessor http)
    {
        if (http.HttpContext is not { } context || context.Items[CanvasMcpKeyGate.CallerItemKey] is not CanvasMcpCaller caller)
        {
            // Unreachable while the gate is installed; a host that mapped the surface and forgot the middleware must not serve it.
            throw new ModelContextProtocol.McpException(CanvasMcpKeyGate.RejectionBody);
        }

        return caller;
    }

    private static CanvasPlacement? Placement(int? x, int? y, int? w, int? h)
        => x is null && y is null && w is null && h is null ? null : new CanvasPlacement { X = x, Y = y, W = w, H = h };

    private static CallToolResult Written(IHttpContextAccessor http, string canvasId, CanvasResult<CanvasChange> result)
        => result.Ok
            ? Reply(new
            {
                widgetId = result.Data!.Widget?.Id,
                rev = result.Data.Widget?.Rev,
                canvasRev = result.Data.Rev,
                canvasId,
                url = CanvasUrl(http, canvasId),
            })
            : Refuse(result.Message);

    private static object WidgetView(CanvasWidgetRecord widget, string? content) => new
    {
        widgetId = widget.Id,
        kind = widget.Kind,
        title = widget.Title,
        author = new { id = widget.AuthorId, name = widget.AuthorName, kind = widget.AuthorKind },
        x = widget.X,
        y = widget.Y,
        w = widget.W,
        h = widget.H,
        rev = widget.Rev,
        questionState = widget.ExpiresUtc == default ? null : CanvasQuestionStates.Of(widget, DateTimeOffset.UtcNow),
        expireAfterHours = widget.ExpireAfterHours > 0 ? widget.ExpireAfterHours : (int?)null,
        removeAfterUtc = widget.RemoveAfterUtc == default ? (DateTimeOffset?)null : widget.RemoveAfterUtc,
        tags = widget.Tags,
        createdUtc = widget.CreatedUtc == default ? (DateTimeOffset?)null : widget.CreatedUtc,
        updatedUtc = widget.ContentWhenUtc == default ? (DateTimeOffset?)null : widget.ContentWhenUtc,
        content,
    };

    /// <summary>The owner page for a canvas, from the request's (forwarded) scheme and host.</summary>
    private static string CanvasUrl(IHttpContextAccessor http, string canvasId)
    {
        var request = http.HttpContext!.Request;
        return $"{request.Scheme}://{request.Host}/canvas/?canvas={Uri.EscapeDataString(canvasId)}";
    }

    internal static CallToolResult Reply(object value)
        => new() { Content = [new TextContentBlock { Text = JsonSerializer.Serialize(value, Json) }], IsError = false };

    internal static CallToolResult Refuse(string message)
        => new() { Content = [new TextContentBlock { Text = message }], IsError = true };
}
