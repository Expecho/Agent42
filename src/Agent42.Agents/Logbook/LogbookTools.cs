using System.ComponentModel;
using Microsoft.Extensions.AI;

namespace Agent42.Agents;

/// <summary>
/// The chat's <c>log_work</c> (ADR 0185), so a chat gets an entry when the user asks for one. The author is the chat, from the grain key and never an
/// argument, and the entry goes when the chat is deleted. <paramref name="writer"/> is null on a host without a logbook.
/// </summary>
public sealed class LogbookTools(ILogbookWriter? writer, string userId, string conversationId, Func<string?> agentName)
{
    public AITool[] Functions() =>
        [AIFunctionFactory.Create(LogWorkAsync, name: LogbookReport.ToolName, description: LogbookReport.ChatDescription)];

    private async Task<string> LogWorkAsync(
        [Description(LogbookReport.TitleArg)] string title,
        [Description(LogbookReport.OutcomeArg)] string outcome,
        [Description(LogbookReport.SummaryArg)] string summary,
        [Description(LogbookReport.ProjectArg)] string? project = null,
        [Description(LogbookReport.LinksArg)] LogbookLinkArg[]? links = null)
    {
        // Outside a run the context is closed, which reads as incognito and refuses.
        var turn = TurnContext.CurrentOrClosed;
        if (writer is null)
        {
            return "The logbook is not available on this host.";
        }

        if (turn.Ephemeral)
        {
            return "Nothing can be logged from an incognito chat: an entry is saved. Ask the user to do it from a normal chat.";
        }

        if (LogbookReport.Refusal(title, outcome, summary, project, links) is { } refusal)
        {
            return refusal;
        }

        if (!turn.TryCountLogbookWrite())
        {
            return $"You already logged {LogbookReport.MaxPerTurn} entries this turn, the limit. Tell the user.";
        }

        // The writer never throws.
        var id = await writer.WriteAsync(userId, new LogbookWork(
            LogbookKinds.Chat, $"chat:{Guid.NewGuid():N}", $"chat:{conversationId}", agentName() ?? "Chat", title, summary, outcome)
        {
            Project = project,
            SourceConversationId = conversationId,
            Links = [.. LogbookReport.Links(links), new LogbookLink("Conversation", $"/?c={Uri.EscapeDataString(conversationId)}")],
        });
        return id is null
            ? "The entry was not saved: the logbook could not be reached or this month is full. Tell the user."
            : $"Logged. Link for the user: /office/?view=logbook&log={id}";
    }
}
