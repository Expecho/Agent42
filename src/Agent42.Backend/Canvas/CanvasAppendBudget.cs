using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// The per-USER hourly budget of log appends (ADR 0166 amendment, log append): a second sliding window beside
/// <see cref="CanvasUserWriteBudget"/>. An append to a log is exempt from the 600/h write budget (a log appended once a second would burn
/// it in ten minutes and block every other widget write) and counted here instead. Process-local like the other limiters (CLAUDE.md
/// rule 12); the owner is exempt (the service never calls it for an Owner author).
/// </summary>
public sealed class CanvasAppendBudget(TimeProvider? clock = null, int limit = CanvasLimits.MaxAppendsPerHourPerUser)
{
    private readonly CanvasWriteLimiter _window = new(clock, limit, TimeSpan.FromHours(1));

    /// <summary>Records one append attempt for <paramref name="userId"/>; false when the user is over the append budget.</summary>
    public bool TryAcquire(string userId) => _window.TryAcquire(userId);
}
