using Agent42.Agents;

namespace Agent42.Backend;

public sealed record AppBuildSessionRequest(
    string Workspace, string Instructions, string Prompt, string Model, IChatClientFactory ChatClientFactory, int MaxToolCalls);

/// <summary>The agent that writes the files in a workspace. The seam that keeps the builder testable without a model.</summary>
public interface IAppBuildSession
{
    /// <summary>Why this session can't run for that model, or null.</summary>
    string? Refusal(IChatClientFactory factory, string model);

    Task RunAsync(AppBuildSessionRequest request, CancellationToken cancellationToken);
}
