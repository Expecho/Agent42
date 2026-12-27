namespace Agent42.Agents;

/// <summary>
/// Runs a user's APPROVED app with the values of the secrets it declared (ADR 0182). Resolved optionally: a host
/// without it (or with <c>Apps:Enabled</c> off) has no app tools, no endpoints and runs no schedules.
/// </summary>
public interface IAppService
{
    /// <param name="expectedHash">When given, refuse if the approved version is no longer this one.</param>
    Task<AppRunResult> RunAsync(
        string userId, string name, string input, string? expectedHash = null, CancellationToken cancellationToken = default);
}
