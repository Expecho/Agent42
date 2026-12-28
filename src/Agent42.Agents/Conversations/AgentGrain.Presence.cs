namespace Agent42.Agents;

public sealed partial class AgentGrain
{
    // The office's port for runs no chat pump carries (ADR 0184), resolved optionally (ADR 0105): a host without the office reports
    // nothing, and the grain constructor stays as it is. A null source is a run that reports nothing on purpose.
    private IRunPresenceTurn? BeginPresence(string? source)
        => source is null
            ? null
            : (ServiceProvider.GetService(typeof(IRunPresence)) as IRunPresence)?.Begin(
                _userId, source, _state.State.AgentId, _state.State.AgentName, ConversationIdFromGrainKey(this.GetPrimaryKeyString()));
}
