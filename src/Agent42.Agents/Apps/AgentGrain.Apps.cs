using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Agent42.Agents;

/// <summary>
/// The chat's user apps (ADR 0182). App tools are added AFTER the static tool filter, behind their own gate: only an
/// <c>app:{name}</c> key listed explicitly, never the <c>null == all</c> sentinel.
/// </summary>
public sealed partial class AgentGrain
{
    private AppTools _appTools = null!;

    // The apps as of _appsRevision; activation-scoped like _mcpServers. Empty unless an app:{name} key is selected.
    private List<UserApp> _apps = [];
    private int _appsRevision = -1;

    private void CreateAppTools() =>
        _appTools = new AppTools(
            GrainFactory, ServiceProvider.GetService<IAppService>(), ServiceProvider.GetService<IAppBuilder>(), _logger,
            _userId, ConversationIdFromGrainKey(this.GetPrimaryKeyString()), () => (_modelId, _chatClientFactory));

    private bool IsAppSelected(string name) => EffectiveEnabledTools().Contains(ToolCatalog.AppKey(name));

    private void AddAppTools(List<AITool> tools, ModelCapabilities capabilities)
    {
        if (capabilities.SupportsTools)
        {
            tools.AddRange(WithDraftOnlyBuiltIns([.. _appTools.RunFunctions(_apps, IsAppSelected)]));
        }
    }

    // Reads the apps when the selection names one and the revision moved. True when the tool set would differ.
    private async Task<bool> RefreshAppsAsync()
    {
        if (ServiceProvider.GetService<IAppService>() is null || !EffectiveEnabledTools().Any(ToolCatalog.IsAppKey))
        {
            var had = _apps.Count > 0;
            (_apps, _appsRevision) = ([], -1);
            return had;
        }

        var snapshot = await GrainFactory.GetGrain<IUserAppsGrain>(_userId).GetAsync();
        if (snapshot.Revision == _appsRevision)
        {
            return false;
        }

        (_apps, _appsRevision) = (snapshot.Apps, snapshot.Revision);
        return true;
    }

    // Before a turn: an approval or a delete made since this chat activated reaches it. Never under a running turn.
    private async Task RefreshAppsForTurnAsync()
    {
        // _turnCts alone misses the non-interactive runs, which publish no stop handle.
        if (_turnCts is null && _runsInFlight <= 1 && await RefreshAppsAsync())
        {
            await RebuildAgentPreservingSessionAsync(_modelId);
        }
    }
}
