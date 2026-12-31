using Microsoft.Extensions.Logging;

namespace Agent42.Agents;

public sealed partial class AgentGrain
{
    // One delegated run of this conversation on its way to the logbook (ADR 0185). End writes at most once, so a push that fails after the
    // run was logged cannot log it again as failed.
    private sealed class LogbookRun(AgentGrain grain, ILogbookWriter writer, string kind, DateTimeOffset startedAt)
    {
        private bool _failed;
        private bool _ended;

        public void Observe(AgentStreamEvent evt) => _failed |= evt.Type == AgentStreamEventType.Error;

        public async Task EndAsync(string? text, bool failed)
        {
            // A turn without a model, or a Copilot chat without its agent, drains normally after a notice: no work was done.
            if (_ended || string.IsNullOrEmpty(grain._modelId) || grain._copilotUnavailable is not null)
            {
                return;
            }

            _ended = true;
            await grain.WriteLogbookAsync(writer, kind, startedAt, text, failed || _failed);
        }
    }

    private LogbookTools? _logbookTools;

    // Resolved optionally, like the canvas port: a host without a logbook gets "not available" from the tool.
    private LogbookTools LogbookTools => _logbookTools ??= new LogbookTools(
        ServiceProvider.GetService(typeof(ILogbookWriter)) as ILogbookWriter, _userId, ConversationIdFromGrainKey(this.GetPrimaryKeyString()),
        () => _state.State.AgentName);

    // Resolved optionally, as the office's port is. A null source is a run that is logged by its own service, or not at all.
    private LogbookRun? BeginLogbook(string? presenceSource)
        => presenceSource is not null && ServiceProvider.GetService(typeof(ILogbookWriter)) is ILogbookWriter writer
            ? new LogbookRun(this, writer, presenceSource == "mail" ? LogbookKinds.Mail : LogbookKinds.Api, _timeProvider.GetUtcNow())
            : null;

    // Agent-run and inbound email start a new conversation on every call, so they merge per agent; the entry then shows the latest run.
    private async Task WriteLogbookAsync(ILogbookWriter writer, string kind, DateTimeOffset startedAt, string? text, bool failed)
    {
        var conversationId = ConversationIdFromGrainKey(this.GetPrimaryKeyString());
        var merged = kind == LogbookKinds.Api ? _state.State.AgentId ?? conversationId : conversationId;
        await writer.WriteAsync(_userId, LogbookWorkOf(
            kind, $"{kind}:{merged}", kind == LogbookKinds.Mail ? "Gmail watch" : await ConversationTitleAsync(conversationId), text, failed) with
        {
            StartedAt = startedAt,
        });
    }

    private async Task LogReminderAsync(string reminderName, string prompt, DateTimeOffset startedAt, string? text, bool failed)
    {
        if (ServiceProvider.GetService(typeof(ILogbookWriter)) is ILogbookWriter writer)
        {
            var key = $"{LogbookKinds.Reminder}:{ConversationIdFromGrainKey(this.GetPrimaryKeyString())}:{reminderName}";
            await writer.WriteAsync(_userId, LogbookWorkOf(LogbookKinds.Reminder, key, prompt, text, failed) with { StartedAt = startedAt });
        }
    }

    private LogbookWork LogbookWorkOf(string kind, string key, string? title, string? text, bool failed)
    {
        var conversationId = ConversationIdFromGrainKey(this.GetPrimaryKeyString());
        var channel = kind switch
        {
            LogbookKinds.Mail => "Gmail watch",
            LogbookKinds.Reminder => "Reminder",
            _ => "Agent run",
        };
        return new LogbookWork(
            kind, key, _state.State.AgentId ?? kind, _state.State.AgentName ?? channel, title,
            string.IsNullOrWhiteSpace(text) ? "No reply." : text, failed ? LogbookOutcomes.Failed : LogbookOutcomes.Done, Daily: true)
        {
            SourceConversationId = conversationId,
            Links = [new LogbookLink("Conversation", $"/?c={Uri.EscapeDataString(conversationId)}")],
        };
    }

    // The title the conversation was listed under: an email's subject, an agent-run's prompt.
    private async Task<string?> ConversationTitleAsync(string conversationId)
    {
        try
        {
            // Bounded like the write itself: the run's push and delivery wait for this.
            var listed = await GrainFactory.GetGrain<IConversationIndexGrain>(_userId).GetConversationsAsync().WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
            return listed.FirstOrDefault(c => c.Id == conversationId)?.Title;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Agent grain {GrainKey} could not read its title for the logbook", this.GetPrimaryKeyString());
            return null;
        }
    }
}
