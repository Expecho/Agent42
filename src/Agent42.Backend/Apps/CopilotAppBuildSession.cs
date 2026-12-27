using Agent42.Agents;
using GitHub.Copilot;
using Microsoft.Agents.AI;
using PermissionDecision = GitHub.Copilot.Rpc.PermissionDecision;

namespace Agent42.Backend;

// GHCP001: the SDK marks its permission RPC types [Experimental], as ADR 0085 accepts.
#pragma warning disable GHCP001

/// <summary>
/// The builder's Copilot session (ADR 0182): default mode (built-in shell and files), the user's provider, a minimal
/// environment, no user tools, MCP, skills or memory. It executes code nobody approved, which adds no capability over a
/// Copilot chat (ADR 0107), so the same kill switch (<c>Copilot:BuiltInToolsEnabled</c>) disables it. Its own client:
/// neither the chats' (Blob SessionFs) nor the fleet's (its own switch) fits.
/// </summary>
public sealed class CopilotAppBuildSession(CopilotRuntimeOptions runtime, ILoggerFactory loggers)
    : IAppBuildSession, IAsyncDisposable
{
    private readonly Lazy<CopilotClient> _client =
        new(() => new CopilotClient(FleetCopilotHost.BuildClientOptions(runtime, loggers.CreateLogger("GitHub.Copilot.Apps"))));

    public string? Refusal(IChatClientFactory factory, string model)
    {
        if (!runtime.BuiltInToolsEnabled)
        {
            return "Building apps needs Copilot's built-in tools, which are switched off on this server.";
        }

        if (!File.Exists(CopilotAgentFactory.RuntimePath(runtime)))
        {
            return "Building apps needs the Copilot runtime, which isn't installed on this server.";
        }

        return factory is ICopilotProviderSource source && source.GetCopilotProvider(model) is not null
            ? null
            : "Copilot can't reach the provider of this chat's model. Pick a Foundry, OpenAI-compatible or GitHub Copilot model.";
    }

    public async Task RunAsync(AppBuildSessionRequest request, CancellationToken cancellationToken)
    {
        var (settings, model) = ((ICopilotProviderSource)request.ChatClientFactory).GetCopilotProvider(request.Model)
            ?? throw new InvalidOperationException("The model has no Copilot provider.");
        var policy = new CopilotPermissionPolicy(request.Workspace);
        var calls = 0;
        var config = new SessionConfig
        {
            Model = model,
            Provider = CopilotAgentFactory.ProviderFor(settings),
            GitHubToken = CopilotAgentFactory.GitHubTokenFor(settings),
            EnableSessionTelemetry = CopilotAgentFactory.TelemetryFor(settings),
            SystemMessage = new SystemMessageConfig { Mode = SystemMessageMode.Append, Content = request.Instructions },
            WorkingDirectory = request.Workspace,
            IncludedBuiltinSkills = [],
            EnableSessionStore = false,
            EnableConfigDiscovery = false,
            SkipCustomInstructions = true,
            EnableOnDemandInstructionDiscovery = false,
            EnableFileHooks = false,
            LargeOutput = new LargeToolOutputConfig { Enabled = false },
            OnPermissionRequest = (permission, invocation) => Interlocked.Increment(ref calls) > request.MaxToolCalls
                ? Task.FromResult<PermissionDecision>(PermissionDecision.Reject("The tool-call limit is reached. Stop now."))
                : policy.HandleAsync(permission, invocation),
        };
        var agent = _client.Value.AsAIAgent(config, ownsClient: false, name: "app-builder");
        await agent.RunAsync(request.Prompt, cancellationToken: cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_client.IsValueCreated)
        {
            await _client.Value.DisposeAsync();
        }
    }
}
