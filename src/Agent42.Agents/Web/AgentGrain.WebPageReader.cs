using Microsoft.Extensions.Logging;

namespace Agent42.Agents;

/// <summary>
/// Whether this run may offer <c>read_web_page</c> (ADR 0160). The tool is registered at build time on every branch, so the
/// per-run decision is made here, once, at every run start, and the Backend's <c>WebPageReaderGateChatClient</c> hides the tool
/// from the model when it is false. Never a grain field (ADR 0106): two runs can be in flight on one activation.
/// </summary>
public sealed partial class AgentGrain
{
    // Reads the user's page reader once for this run and records whether one exists. Not limited to interactive turns
    // (reminders, agent-run, email and fleet-result turns may read pages). Fails closed: a throwing or null resolver, or a
    // null reader, hides the tool, and a settings read never bricks a turn.
    private async Task ApplyWebPageReaderAvailabilityAsync(TurnContext turn)
    {
        var available = false;
        try
        {
            available = await _webSearch.ResolvePageReaderAsync(_userId, CancellationToken.None) is not null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Agent grain {GrainKey} could not resolve the page reader; read_web_page is hidden.", this.GetPrimaryKeyString());
        }

        turn.SetWebPageReaderAvailable(available);
    }

    // The user's any-public-URL switch for this run (ADR 0164), read once at run start and only when a person is driving the turn
    // (a browser stream or the chat gateway); email-in, agent-run, reminders, MCP-drained and fleet-result runs stay strict without
    // a read. Fails closed: a throwing resolver leaves the strict allowlist and never bricks a turn.
    private async Task ApplyAnyPublicUrlAsync(TurnContext turn, bool personDriven)
    {
        if (!personDriven)
        {
            return;
        }

        try
        {
            turn.SetAnyPublicUrlAllowed(await _webSearch.AnyPublicUrlAllowedAsync(_userId, CancellationToken.None));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Agent grain {GrainKey} could not read the any-public-URL setting; the allowlist stays strict.", this.GetPrimaryKeyString());
        }
    }
}
