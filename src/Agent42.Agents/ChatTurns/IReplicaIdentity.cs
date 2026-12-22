namespace Agent42.Agents;

/// <summary>
/// Which replica this process is, stamped into a chat turn's meta so a reader can tell "its owner is alive" from "its owner
/// is gone" (ADR 0153, D4). On every host that uses <c>ClusteringRegistration</c> it is also the Orleans <c>SiloName</c> (ADR 0174; not under the Aspire resource's own clustering), so a membership entry named X maps straight to
/// "work owned by replica X".
/// </summary>
public interface IReplicaIdentity
{
    string ReplicaId { get; }
}

/// <summary>
/// The one name of this process, computed once: <c>CONTAINER_APP_REPLICA_NAME</c> when the platform sets it (measured on ACA,
/// spike S1(c): unique per replica and per revision, e.g. <c>app--ayc4igs-797f4c6954-f75j6</c>), else a name generated once per
/// process. A static so the silo options (built before DI exists) and <see cref="IReplicaIdentity"/> can never disagree.
/// </summary>
public static class ReplicaName
{
    public static string Current { get; } =
        Environment.GetEnvironmentVariable("CONTAINER_APP_REPLICA_NAME") is { Length: > 0 } name
            ? name
            : $"replica-{Guid.NewGuid():N}";
}

/// <summary><see cref="IReplicaIdentity"/> over <see cref="ReplicaName.Current"/>.</summary>
public sealed class EnvironmentReplicaIdentity : IReplicaIdentity
{
    public string ReplicaId => ReplicaName.Current;
}
