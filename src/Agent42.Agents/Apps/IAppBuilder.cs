namespace Agent42.Agents;

/// <summary>A request to write (or change) one app from a description, on the chat's own model.</summary>
public sealed record AppBuildRequest(
    string UserId, string? ConversationId, string Name, string Spec, string Model, IChatClientFactory ChatClientFactory);

/// <summary>
/// Builds an app in the background (ADR 0182) and ends in a draft awaiting approval, or a recorded build error. It runs
/// unapproved code: approval gates what is saved, scheduled and given real secrets.
/// </summary>
public interface IAppBuilder
{
    /// <summary>Starts a build. Returns why it could not be started, or null.</summary>
    Task<string?> StartAsync(AppBuildRequest request);
}
