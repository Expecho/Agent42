using System.Text.Json;

namespace Agent42.Agents;

/// <summary>
/// One piece of work a replica is running: the pointer the janitor follows (ADR 0175). <see cref="Kind"/> picks the
/// <see cref="IInFlightFinalizer"/>; <see cref="Id"/> is the turn id or the fleet task id; <see cref="ConversationId"/> is empty for a task.
/// </summary>
public sealed record InFlightMarker(
    string Kind, string UserId, string ConversationId, string Id, string OwnerReplicaId, DateTimeOffset StartedUtc);

/// <summary>The kinds of work that leave a marker. A string, not an enum, so a finaliser registered by another feature needs no change here.</summary>
public static class InFlightKinds
{
    public const string ChatTurn = "chat-turn";
    public const string FleetTask = "fleet-task";
    public const string BackgroundRun = "background-run";
    public const string MailWatch = "mail-watch";
}

/// <summary>
/// The in-flight index (ADR 0175): one small blob per running work item, written when the work starts and deleted when it ends, over the same
/// <see cref="IChatTurnBlobs"/> seam as the turn logs (so Azure Blob in prod, the data volume when self-hosted, memory in tests). One blob per
/// item means no shared list to read-modify-write and no hot spot; a crashed owner simply leaves its markers behind, which is the point. The
/// layout is <c>_inflight/{replica}/{kind}/{user}/{id}</c>, every segment escaped with <see cref="Uri.EscapeDataString(string)"/>.
/// </summary>
public sealed class InFlightMarkers(IChatTurnBlobs blobs)
{
    /// <summary>The folder. A user id is never this, a Entra object id is a GUID.</summary>
    public const string Root = "_inflight/";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public Task PutAsync(InFlightMarker marker, CancellationToken cancellationToken = default)
        => blobs.PutAsync(KeyOf(marker), JsonSerializer.SerializeToUtf8Bytes(marker, JsonOptions), cancellationToken);

    public Task RemoveAsync(InFlightMarker marker, CancellationToken cancellationToken = default)
        => blobs.DeleteAsync(KeyOf(marker), cancellationToken);

    /// <summary>Every marker, any owner. An unreadable one is skipped (the sweeper removes it with the rest).</summary>
    public async Task<IReadOnlyList<InFlightMarker>> ListAsync(CancellationToken cancellationToken = default)
    {
        var markers = new List<InFlightMarker>();
        foreach (var item in await blobs.ListAsync(Root, cancellationToken))
        {
            if (await blobs.GetAsync(item.Key, cancellationToken) is not { } bytes)
            {
                continue;
            }

            try
            {
                if (JsonSerializer.Deserialize<InFlightMarker>(bytes, JsonOptions) is { } marker)
                {
                    markers.Add(marker);
                }
            }
            catch (JsonException)
            {
                // A torn or foreign blob: not ours to finalise.
            }
        }

        return markers;
    }

    private static string KeyOf(InFlightMarker m)
        => $"{Root}{Uri.EscapeDataString(m.OwnerReplicaId)}/{Uri.EscapeDataString(m.Kind)}/{Uri.EscapeDataString(m.UserId)}/{Uri.EscapeDataString(m.Id)}";
}

/// <summary>What a finaliser found at a marker.</summary>
public enum InFlightOutcome
{
    /// <summary>The owner is alive and the work still runs: the marker stays.</summary>
    Live,

    /// <summary>The work is terminal, gone, or was just finalised by this call: the marker can go.</summary>
    Settled,
}

/// <summary>
/// Settles one kind of orphaned work (ADR 0175). The janitor calls it for every marker. It must be idempotent and must never touch work whose
/// owner is alive: an owner is gone when its replica name is in <paramref name="deadReplicas"/> (membership said Dead) or its heartbeat is stale
/// (<see cref="InFlightOwnership"/>).
/// </summary>
public interface IInFlightFinalizer
{
    string Kind { get; }

    Task<InFlightOutcome> FinalizeAsync(InFlightMarker marker, IReadOnlySet<string> deadReplicas, CancellationToken cancellationToken);
}

/// <summary>The chat turn's finaliser: the owner's turn meta is rewritten <c>Running -> Interrupted</c> by compare-and-set.</summary>
public sealed class ChatTurnFinalizer(ChatTurnStore store) : IInFlightFinalizer
{
    public string Kind => InFlightKinds.ChatTurn;

    public async Task<InFlightOutcome> FinalizeAsync(InFlightMarker marker, IReadOnlySet<string> deadReplicas, CancellationToken cancellationToken)
        => await store.InterruptIfOrphanedAsync(marker.UserId, marker.ConversationId, marker.Id, deadReplicas, cancellationToken)
            ? InFlightOutcome.Settled
            : await store.GetMetaAsync(marker.UserId, marker.ConversationId, marker.Id, cancellationToken) is { Status: ChatTurnStatus.Running }
                ? InFlightOutcome.Live
                : InFlightOutcome.Settled;
}

/// <summary>The janitor's finaliser for an interrupted <c>__mailwatch</c> turn (ADR 0175): asks the conversation's grain to re-run its pending turn once.</summary>
public sealed class MailWatchFinalizer(IGrainFactory grains) : IInFlightFinalizer
{
    public string Kind => InFlightKinds.MailWatch;

    public async Task<InFlightOutcome> FinalizeAsync(InFlightMarker marker, IReadOnlySet<string> deadReplicas, CancellationToken cancellationToken)
        => await grains.GetGrain<IAgentGrain>($"{marker.UserId}/{marker.ConversationId}").RedriveMailWatchAsync()
            ? InFlightOutcome.Settled
            : InFlightOutcome.Live;
}

/// <summary>
/// The sweep the janitor runs (ADR 0175): every marker goes to its kind's finaliser, and a settled one is removed. A plain class so a test drives
/// it without a silo. One at a time per instance; a finaliser failure is logged-by-caller and leaves the marker for the next pass.
/// </summary>
public sealed class InFlightRecovery(InFlightMarkers markers, IEnumerable<IInFlightFinalizer> finalizers)
{
    private readonly Dictionary<string, IInFlightFinalizer> _byKind = finalizers.ToDictionary(f => f.Kind, StringComparer.Ordinal);
    private readonly SemaphoreSlim _one = new(1, 1);

    /// <summary>Settles what it can; returns how many markers were settled.</summary>
    public async Task<int> RecoverAsync(IReadOnlySet<string> deadReplicas, CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken);
        try
        {
            var settled = 0;
            foreach (var marker in (await markers.ListAsync(cancellationToken)).OrderBy(m => m.Kind == InFlightKinds.ChatTurn ? 0 : 1))
            {
                if (!_byKind.TryGetValue(marker.Kind, out var finalizer))
                {
                    continue;
                }

                if (await finalizer.FinalizeAsync(marker, deadReplicas, cancellationToken) == InFlightOutcome.Settled)
                {
                    await markers.RemoveAsync(marker, cancellationToken);
                    settled++;
                }
            }

            return settled;
        }
        finally
        {
            _one.Release();
        }
    }
}
