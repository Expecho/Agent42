namespace Agent42.Agents;

/// <summary>
/// The grain's door to single-agent background runs (ADR 0165): <c>run_in_background</c> starts one tied to the conversation. A
/// port (ADR 0105, rule 7) because the run is driven in-process in the Backend (it needs the resumable-turn runner, which is not a
/// grain): the Backend registers its service, and every other host gets <see cref="DisabledBackgroundRunLauncher"/> through the
/// grain's optional constructor parameter.
/// </summary>
public interface IBackgroundRunLauncher
{
    /// <summary>
    /// Starts a run for <paramref name="userId"/> that reports back to <paramref name="originConversationId"/>.
    /// <paramref name="model"/> is the origin's model, used when the user's catalog still has it. Returns the run id (the new chat's
    /// id), or why it didn't start, as text for the model.
    /// </summary>
    Task<BackgroundRunLaunchResult> StartAsync(
        string userId, string originConversationId, string task, string? model, CancellationToken cancellationToken = default);

    /// <summary>
    /// The crash backstop's decision (ADR 0165), called by the run conversation's <c>__bgrun</c> reminder tick. Finalises the run
    /// as interrupted ONLY if it is still recorded as running AND the DURABLE turn state is terminal or its heartbeat is stale; a live
    /// run (on this or the other replica during a rollover) is left alone. Idempotent; runs no model turn.
    /// </summary>
    Task ReconcileAsync(string userId, string runId, CancellationToken cancellationToken = default);
}

/// <summary>How a start went: the new run's id, or the reason it didn't start (as text for the model, and as a kind the HTTP surface maps to a status, never by matching the text).</summary>
public sealed record BackgroundRunLaunchResult(string? RunId, string? Error, BackgroundRunRefusal Refusal = BackgroundRunRefusal.Failed);

/// <summary>Why a start was refused.</summary>
public enum BackgroundRunRefusal
{
    /// <summary>Not refused on a rule: the start itself failed (the default for an error).</summary>
    Failed,

    /// <summary>Background runs are off or unavailable on this host (503).</summary>
    Disabled,

    /// <summary>The user already has a run going (409).</summary>
    UserBusy,

    /// <summary>The global cap is reached (429).</summary>
    AtCapacity,

    /// <summary>Not allowed from this chat, for example a Copilot chat or agent (409).</summary>
    NotAllowed,
}

/// <summary>The port's stand-in for a host without background runs: every start is refused.</summary>
public sealed class DisabledBackgroundRunLauncher : IBackgroundRunLauncher
{
    public const string Unavailable = "Background runs aren't available here.";

    public Task<BackgroundRunLaunchResult> StartAsync(
        string userId, string originConversationId, string task, string? model, CancellationToken cancellationToken = default)
        => Task.FromResult(new BackgroundRunLaunchResult(null, Unavailable, BackgroundRunRefusal.Disabled));

    public Task ReconcileAsync(string userId, string runId, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
