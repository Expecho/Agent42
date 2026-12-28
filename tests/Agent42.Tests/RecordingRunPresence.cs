using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>An <see cref="IRunPresence"/> that records each run a producer showed, and how it ended.</summary>
public sealed class RecordingRunPresence : IRunPresence
{
    private readonly Lock _gate = new();
    private readonly List<Run> _runs = [];

    public sealed class Run(string userId, string source, string? agentId, string conversationId) : IRunPresenceTurn
    {
        public string UserId => userId;

        public string Source => source;

        public string? AgentId => agentId;

        public string ConversationId => conversationId;

        public int Events { get; private set; }

        /// <summary>Null while the run is going.</summary>
        public bool? Failed { get; private set; }

        public void OnEvent(AgentStreamEvent evt) => Events++;

        public void End(bool failed) => Failed = failed;
    }

    public IReadOnlyList<Run> RunsFor(string userId)
    {
        lock (_gate)
        {
            return [.. _runs.Where(r => r.UserId == userId)];
        }
    }

    public IRunPresenceTurn? Begin(string userId, string source, string? agentId, string? agentName, string conversationId)
    {
        var run = new Run(userId, source, agentId, conversationId);
        lock (_gate)
        {
            _runs.Add(run);
        }

        return run;
    }
}
