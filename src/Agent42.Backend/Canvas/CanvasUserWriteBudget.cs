using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// The per-USER write budget (ADR 0166 amendment, quotas): one hourly sliding window shared by every agent key and chat author of a
/// user, on top of the per-author minute limit. Process-local like <see cref="CanvasWriteLimiter"/> (CLAUDE.md rule 12). The owner
/// is exempt (the service never calls it for an Owner author).
/// </summary>
public sealed class CanvasUserWriteBudget(TimeProvider? clock = null, int limit = CanvasLimits.MaxWritesPerHourPerUser)
{
    private readonly CanvasWriteLimiter _window = new(clock, limit, TimeSpan.FromHours(1));

    /// <summary>Records one write attempt for <paramref name="userId"/>; false when the user is over budget.</summary>
    public bool TryAcquire(string userId) => _window.TryAcquire(userId);
}
