using Agent42.Agents;

namespace Agent42.Backend;

public sealed partial class ChatTurnRunner
{
    /// <summary>
    /// The virtual office's observer for one turn (ADR 0173), or null: no office, an incognito turn (the caller passes none), or a plain chat
    /// (no stored agent: plain chats get no avatar). The stored agent is resolved ONCE per turn from the conversation index, and a failure to
    /// resolve it means no observer, never a failed turn.
    /// </summary>
    private async Task<IOfficeTurnObserver?> OfficeObserverAsync(string userId, string conversationId, string turnId, OfficeTurnTag? tag)
    {
        if (officeActivity is null)
        {
            return null;
        }

        if (tag?.BackgroundRunId is { } runId)
        {
            return new OfficeChatMapper(officeActivity, userId, turnId, runId);
        }

        if (grains is null)
        {
            return null;
        }

        try
        {
            var conversations = await grains.GetGrain<IConversationIndexGrain>(userId).GetConversationsAsync();
            if (conversations.FirstOrDefault(c => c.Id == conversationId) is not { AgentId: { Length: > 0 } agentId } info)
            {
                return null;
            }

            var mapper = new OfficeChatMapper(officeActivity, userId, turnId, agentId, info.AgentName ?? "Agent", OfficeIds.Chat(conversationId));
            mapper.Begin();
            return mapper;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The office could not resolve the agent of a chat turn");
            return null;
        }
    }
}
