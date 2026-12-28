using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// <see cref="IRunPresence"/> over the office (ADR 0184). A stored agent's run lights its own avatar; any other run gets the avatar of
/// the channel it came through, <c>channel:{source}</c>. Every run has its own turn id, so two at once settle only when both end.
/// </summary>
public sealed class RunPresence(IOfficeActivity office, ILogger<RunPresence> logger) : IRunPresence
{
    private static readonly Dictionary<string, string> Channels = new(StringComparer.Ordinal)
    {
        ["telegram"] = "Telegram",
        ["slack"] = "Slack",
        ["discord"] = "Discord",
        ["signal"] = "Signal",
        ["reminders"] = "Reminders",
        ["mail"] = "Mail",
        ["api"] = "API",
    };

    public IRunPresenceTurn? Begin(string userId, string source, string? agentId, string? agentName, string conversationId)
    {
        try
        {
            // A chat connection names its platform in Pascal case; the avatar id and the lookup are lower case.
            source = source.ToLowerInvariant();
            var turnId = Guid.NewGuid().ToString("N");
            var link = OfficeIds.Chat(conversationId);
            var mapper = string.IsNullOrEmpty(agentId)
                ? OfficeChatMapper.ForChannel(office, userId, turnId, source, Channels.GetValueOrDefault(source, source), link)
                : new OfficeChatMapper(office, userId, turnId, agentId, agentName ?? "Agent", link);
            mapper.Begin();
            return new Turn(mapper, logger);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The office could not be told about a run from {Source}", source);
            return null;
        }
    }

    private sealed class Turn(OfficeChatMapper mapper, ILogger logger) : IRunPresenceTurn
    {
        public void OnEvent(AgentStreamEvent evt) => Guarded(() => mapper.OnEvent(evt));

        public void End(bool failed) => Guarded(() => mapper.OnEnd(failed ? ChatTurnStatus.Failed : ChatTurnStatus.Completed, stopped: false));

        private void Guarded(Action report)
        {
            try
            {
                report();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "The office could not be told about a run");
            }
        }
    }
}
