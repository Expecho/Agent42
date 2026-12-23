namespace Agent42.Agents;

/// <summary>
/// The ONE staleness rule of in-flight work (ADR 0174/0175): a piece of work (a chat turn, a fleet task, a background run) names the
/// replica that owns it and stamps a heartbeat while it runs. Work whose heartbeat is older than the allowed gap, or was never
/// stamped, has no live owner. Evaluated by readers and by the recovery paths alike; the rule never decides alone to REWRITE a
/// record, which needs the compare-and-set finalisation of the caller.
/// </summary>
public static class InFlightOwnership
{
    /// <summary>True when the heartbeat is missing or older than <paramref name="staleAfter"/> at <paramref name="now"/>.</summary>
    public static bool IsHeartbeatStale(DateTimeOffset? lastHeartbeatUtc, DateTimeOffset now, TimeSpan staleAfter)
        => lastHeartbeatUtc is null || now - lastHeartbeatUtc.Value > staleAfter;
}
