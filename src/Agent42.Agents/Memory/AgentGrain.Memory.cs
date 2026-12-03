using Hindsight.AgentFramework;
using Microsoft.Agents.AI;

namespace Agent42.Agents;

/// <summary>
/// Long-term memory across conversations (ADR 0056): a Hindsight context provider that recalls this
/// user's memories before each model call and retains the turn's transcript afterwards. Since ADR 0104 the
/// recall reaches the model as a trailing user-role message (<see cref="TrailingContextProvider"/>), not in the
/// instructions, so it no longer breaks the cached request prefix. One bank per user, keyed on the userId parsed off the grain key.
///
/// Since ADR 0057 it is no longer always-on: it is a selectable tool (ToolCatalog.Memory), gated at the
/// three ADR 0021 layers on top of the operator's Hindsight:ApiKey.
/// </summary>
public sealed partial class AgentGrain
{
    // Builds the memory provider, or null when it is off. Two independent gates, and the ORDER matters:
    //   1. no Hindsight client configured — the OPERATOR's off switch (see HindsightIntegration), and the
    //      reason UnconfiguredMemory_MakesNoCalls asserts ZERO calls rather than failing ones. Keep it FIRST.
    //   2. the effective selection does not contain ToolCatalog.Memory — the USER's off switch (ADR 0057).
    // Attached in BuildAgent alongside the RAG provider.
    //
    // WHY THE SELECTION IS READ HERE, AT BUILD TIME, WHILE INCOGNITO BELOW IS NOT. The two gates have
    // deliberately different lifetimes and folding one into the other is wrong in both directions. The two
    // layers a user changes deliberately both REBUILD the agent — SetEnabledToolsAsync does the explicit
    // snapshot/rebuild/restore/write dance, BindAgentAsync rebuilds, and activation builds from scratch —
    // so a value read here cannot go stale on them. Incognito cannot be read this way at all: it is
    // per run, and nothing rebuilds between turns of a warm activation. Do NOT "fix" IsEnabled into
    // carrying the selection too, and do NOT move this check into a delegate.
    // TogglingMemoryMidChat_DetachesOnTheSameActivation is the guard on the rebuild half.
    //
    // THE ONE LAYER THAT IS STALE, and it is not a defect introduced here: _userDefaultEnabledTools is
    // assigned only in OnActivateAsync, so changing the Preferences DEFAULT does not rebuild a warm grain
    // (the documented accepted staleness of ADR 0021, identical for every key). The stakes differ though —
    // a stale web_search leaves a tool available one activation too long, while a stale memory keeps
    // POSTing the conversation to a third party. The per-conversation override is the immediate control.
    // Said plainly because an earlier draft claimed the read "can never go stale", which is false.
    //
    // The gate lives in this small partial rather than as a fourth `if` in BuildAgent's contextProviders
    // block on purpose: cognitive_complexity_max is 15, enforced at build time by S3776 at error severity
    // (ADR 0050/0051), and BuildAgent already sits near it — ADR 0056 divergence #3 records this same
    // feature tipping a composition root over by adding one branch. Passing an argument adds none there.
    //
    // THE ORDERING TRAP, and the reason IsEnabled is a delegate rather than a bool. BuildAgent runs on
    // ACTIVATION and on the five rebuild paths (BindAgentAsync, SwitchModelAsync, RebindModelAsync,
    // RegisterDocumentAsync, SetEnabledToolsAsync) — never per turn. Incognito belongs to the run (its
    // TurnContext, ADR 0106). A provider that captured it as a VALUE here would freeze whatever it was when
    // the agent was built, and then be wrong for every later turn of a warm activation — silently retaining
    // an incognito chat, or silently refusing to remember a normal one. The delegate reads
    // TurnContext.CurrentOrClosed at invoke time instead, which is the run's own context (both provider hooks
    // run inside the run's pulls, measured on AF 1.23) and fails closed — memory OFF — outside a run. The
    // regression guard is EphemeralTurn_NeitherRecallsNorRetains + MemoryResumes_OnTheNormalTurnAfterAn-
    // EphemeralOne, and which of the two actually catches a captured value was MEASURED (see the table on
    // those tests): the realistic bug fails both, but a gate stuck permanently OFF fails only
    // MemoryResumes_… — so that is the load-bearing one, and deleting it as redundant is backwards.
    //
    // The bank is read from the grain key rather than from _userId so it carries no dependency on
    // OnActivateAsync having run its assignments first.
    //
    // Wrapped in TrailingContextProvider (ADR 0104): Hindsight puts its recall in Instructions, which sit at the
    // front of the cached request prefix and would change it on every turn.
    private AIContextProvider? BuildMemoryProvider(ISet<string> enabled)
    {
        if (_memory.Client is null || !enabled.Contains(ToolCatalog.Memory))
        {
            return null;
        }

        return new TrailingContextProvider(new HindsightMemoryProvider(
            _memory.Client,
            new HindsightOptions
            {
                BankId = UserIdFromGrainKey(this.GetPrimaryKeyString()),
                Mission = _memory.Mission,
                IsEnabled = () => TurnContext.CurrentOrClosed is { Ephemeral: false, DraftOnly: false },
            }));
    }
}
