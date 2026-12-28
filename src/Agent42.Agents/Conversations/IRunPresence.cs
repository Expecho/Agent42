namespace Agent42.Agents;

/// <summary>
/// Shows work that no chat pump carries in the virtual office (ADR 0184): a chat-app reply, a fired reminder, a mail watch, an
/// agent-run call. Optional: a host without the office registers none. An implementation never blocks and never throws into a run.
/// </summary>
public interface IRunPresence
{
    /// <summary>
    /// A run began. <paramref name="source"/> is where it came from (a chat platform, <c>reminders</c>, <c>mail</c> or <c>api</c>):
    /// a stored agent's run shows on its own avatar, any other on the source's channel avatar.
    /// </summary>
    IRunPresenceTurn? Begin(string userId, string source, string? agentId, string? agentName, string conversationId);
}

/// <summary>One run's presence: the events it streams, then how it ended.</summary>
public interface IRunPresenceTurn
{
    void OnEvent(AgentStreamEvent evt);

    void End(bool failed);
}
