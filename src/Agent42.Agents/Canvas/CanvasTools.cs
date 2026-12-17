using System.ComponentModel;
using System.Globalization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Agent42.Agents;

/// <summary>
/// The chat's canvas tools (plan canvas-chat-push): <c>canvas_list</c>, <c>canvas_push</c> and <c>canvas_update</c>. They write through the
/// <see cref="ICanvasWriter"/> port (the service is in the Backend) as a <see cref="CanvasAuthorKind.Chat"/> author whose id is
/// <c>chat:{conversationId}</c>, taken from the grain key and never from an argument, so two chats never share an author and a chat can
/// update only its own widgets. Every result is short text (an id, a revision and a link), never the widget body: a tool result is
/// persisted into the 2 MB session (ADR 0004).
///
/// <para>The refusals are read from the run's <see cref="TurnContext"/> (ADR 0106), never from a field: an incognito turn (a canvas
/// persists, the user chose not to), and the per-turn write cap. A host with no port reports "not available". html and image
/// widgets are refused here, before the port, so nothing is written (P1).</para>
///
/// <para>Built per grain activation with <c>new</c> (the <see cref="BackgroundRunTools"/> shape). <paramref name="writer"/> is null on a host
/// that registered no <see cref="ICanvasWriter"/>; <paramref name="agentName"/> is a delegate because the agent's name can change.</para>
/// </summary>
public sealed class CanvasTools(
    ICanvasWriter? writer, ILogger logger, string grainKey, string userId, string conversationId, Func<string?> agentName)
{
    public const string Unavailable = "Canvas is not available on this host.";

    public AITool[] Functions() =>
    [
        AIFunctionFactory.Create(ListAsync, name: CanvasToolLimits.ListToolName, description: CanvasToolDescriptions.ChatList),
        AIFunctionFactory.Create(PushAsync, name: CanvasToolLimits.PushToolName, description: CanvasToolDescriptions.ChatPush),
        AIFunctionFactory.Create(UpdateAsync, name: CanvasToolLimits.UpdateToolName, description: CanvasToolDescriptions.ChatUpdate),
    ];

    private CanvasAuthor Author => CanvasToolLimits.ChatAuthor(conversationId, agentName());

    private async Task<string> ListAsync()
    {
        if (Refusal(forWrite: false) is { } refusal)
        {
            return refusal;
        }

        return await GuardAsync("list canvases", async () =>
        {
            var result = await writer!.ListAsync(userId, Author);
            if (!result.Ok)
            {
                return result.Message;
            }

            return result.Canvases.Count == 0
                ? "The user has no canvases yet. Ask them to create one on the Canvas page (/canvas/)."
                : "Canvases (canvasId: title):\n" + string.Join('\n', result.Canvases.Select(c => $"{c.Id}: {c.Title}"));
        });
    }

    private async Task<string> PushAsync(
        [Description("The canvasId from canvas_list.")] string canvasId,
        [Description("markdown, text, status, url, table, chart, diagram, metric, checklist, log or code.")] string kind,
        [Description("The widget title, at most 100 characters.")] string title,
        [Description("The widget content: a string whose shape depends on kind (see the tool description).")] string content,
        [Description(CanvasToolDescriptions.ExpireAfterHoursArg)] int expireAfterHours = 0,
        [Description(CanvasToolDescriptions.TagsArg)] string[]? tags = null)
    {
        var refusal = Refusal(forWrite: true) ?? KindRefusal(kind);
        if (refusal is not null)
        {
            return refusal;
        }

        return await GuardAsync("push a widget", async () =>
        {
            var result = await writer!.PushAsync(userId, Author, canvasId, kind.Trim(), title, content, expireAfterHours, tags);
            return Written(canvasId, result, "Pushed");
        });
    }

    private async Task<string> UpdateAsync(
        [Description("The canvasId the widget is on.")] string canvasId,
        [Description("The widgetId from your earlier canvas_push.")] string widgetId,
        [Description("The complete new content, same shape as canvas_push. Omit to keep the content.")] string? content = null,
        [Description("A new title. Omit to keep it.")] string? title = null,
        [Description("Lines to add to the END of a log widget (kind log), one entry per line. Instead of content and title.")] string? append = null,
        [Description(CanvasToolDescriptions.ExpireAfterHoursArg + " Omit to leave it as it is; 0 removes it.")] int? expireAfterHours = null,
        [Description(CanvasToolDescriptions.TagsArg + " Omit to leave the tags as they are; [] removes them.")] string[]? tags = null)
    {
        if (Refusal(forWrite: true) is { } refusal)
        {
            return refusal;
        }

        if (append is not null)
        {
            return content is null && title is null && expireAfterHours is null && tags is null
                ? await AppendLinesAsync(canvasId, widgetId, append)
                : "Give append on its own: it cannot be combined with content, a title, tags or expireAfterHours.";
        }

        if (content is null && title is null && expireAfterHours is null && tags is null)
        {
            return "Nothing to update: give a title, content, tags, expireAfterHours or a combination.";
        }

        return await GuardAsync("update a widget", async () =>
        {
            var result = await writer!.UpdateAsync(userId, Author, canvasId, widgetId, title, content, expireAfterHours, tags);
            return Written(canvasId, result, "Updated");
        });
    }

    private async Task<string> AppendLinesAsync(string canvasId, string widgetId, string append)
    {
        return await GuardAsync("append to a widget", async () =>
        {
            var result = await writer!.AppendAsync(userId, Author, canvasId, widgetId, append);
            return Written(canvasId, result, "Appended to");
        });
    }

    // In order: the missing port, incognito, then (for a write) the per-turn cap. Outside a run the context is Closed (ephemeral), so a
    // tool reached without a run fails closed.
    private string? Refusal(bool forWrite)
    {
        if (writer is null)
        {
            return Unavailable;
        }

        var context = TurnContext.CurrentOrClosed;
        if (context.Ephemeral)
        {
            return "Canvases can't be used in an incognito chat: a canvas is saved. Ask the user to do it from a normal chat.";
        }

        return forWrite && context.CanvasWrites >= CanvasToolLimits.MaxPushesPerTurn
            ? $"You already made {CanvasToolLimits.MaxPushesPerTurn} canvas writes this turn, the limit. Tell the user, and continue on their next message."
            : null;
    }

    /// <summary>Only the kinds a chat may push. html and image are refused here, whatever the port would do (P1).</summary>
    private static string? KindRefusal(string kind)
    {
        if (CanvasWidgetKinds.TryParse(kind, out var parsed) && CanvasToolLimits.AllowedKinds.Contains(parsed))
        {
            return null;
        }

        return CanvasWidgetKinds.TryParse(kind, out _)
            ? $"A chat can't push '{kind.Trim()}' widgets (they can run code, or load or send data to outside services). Use one of: {CanvasToolLimits.AllowedKindNames}."
            : $"Unknown widget kind. Use one of: {CanvasToolLimits.AllowedKindNames}.";
    }

    private static string Written(string canvasId, CanvasPushOutcome result, string verb)
    {
        if (!result.Ok)
        {
            return $"The canvas refused it: {result.Message}";
        }

        TurnContext.CurrentOrClosed.RecordCanvasWrite();
        return $"{verb} widget {result.WidgetId} (rev {result.WidgetRev.ToString(CultureInfo.InvariantCulture)}). "
            + $"Link for the user: {CanvasToolLimits.WidgetLink(canvasId, result.WidgetId!)}"
            + (result.Note is null ? "" : " " + result.Note);
    }

    private async Task<string> GuardAsync(string what, Func<Task<string>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A tool must never brick the turn (the FleetTools shape).
            logger.LogError(ex, "Agent grain {GrainKey} failed to {What}", grainKey, what);
            return $"I could not {what}: {ex.Message}";
        }
    }
}
