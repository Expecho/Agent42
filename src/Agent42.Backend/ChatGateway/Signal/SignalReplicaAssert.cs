namespace Agent42.Backend;

/// <summary>
/// Signal is single-replica by design (ADR 0111 phase 3, ADR 0179): signal-cli's store must never be open in two revisions at once, and its
/// JSON-RPC daemon is reachable only on the replica that holds the gateway lease. The lease covers a rollover overlap; it does not make a fleet of
/// replicas safe to serve the Signal endpoints. So an app configured to scale past one replica (<c>Scale:MaxReplicas</c>, set by the Bicep from
/// <c>maxReplicas</c>) with Signal on refuses to start.
/// </summary>
public static class SignalReplicaAssert
{
    /// <summary>Throws when Signal is enabled and the configured replica ceiling is above one. An unset ceiling is one.</summary>
    public static void Check(IConfiguration configuration)
    {
        if (configuration.GetValue<bool>("ChatGateway:Signal:Enabled") && configuration.GetValue("Scale:MaxReplicas", 1) > 1)
        {
            throw new InvalidOperationException(
                "ChatGateway:Signal:Enabled needs a single replica, but Scale:MaxReplicas is above 1: signal-cli's store and daemon are single-replica (ADR 0179). "
                + "Turn Signal off or set maxReplicas to 1.");
        }
    }
}