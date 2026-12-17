namespace Agent42.Backend;

/// <summary>
/// The port a producer (fleet, chat turns, background runs, canvas) reports presence through (ADR 0173). Producers take it as an
/// OPTIONAL constructor dependency and treat null as a no-op, and an implementation never blocks and never throws into a run.
/// </summary>
public interface IOfficeActivity
{
    /// <summary>Reports one avatar's new state for a user (the post-alias user id).</summary>
    void Report(string userId, OfficeSignal signal);
}
