using Agent42.Agents;
using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>The fleet's caps count what OTHER replicas run (ADR 0176, plan step 12), not only this process's registry.</summary>
public sealed partial class FleetTaskServiceTests
{
    private FleetTaskService ServiceOnReplicaB(FleetOptions options)
    {
        _replica = "replica-b";
        _markers = new InFlightMarkers(new InMemoryChatTurnBlobs());
        return Service(options);
    }

    private Task MarkRunningElsewhere(string user, string id)
        => _markers!.PutAsync(new InFlightMarker(InFlightKinds.FleetTask, user, "", id, "replica-a", DateTimeOffset.UtcNow));

    [Fact]
    public async Task Submit_WhenTheUserRunsATaskOnAnotherReplica_IsRefused()
    {
        var service = ServiceOnReplicaB(Held);
        await _store.SaveTaskAsync(Record("t-elsewhere", Alice, FleetTaskStatus.Running) with { OwnerReplicaId = "replica-a", LastHeartbeatUtc = DateTimeOffset.UtcNow });

        var (taskId, error) = await service.SubmitAsync(Alice, new(OnePlan, Model: FleetRunHarness.ModelA));

        Assert.Null(taskId);
        Assert.Contains("already running", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Submit_WhenTheOtherReplicasTaskIsStale_IsAllowed_AndAnotherUserIsNotBlocked()
    {
        var service = ServiceOnReplicaB(Held);
        await _store.SaveTaskAsync(Record("t-gone", Alice, FleetTaskStatus.Running) with { OwnerReplicaId = "replica-a", LastHeartbeatUtc = DateTimeOffset.UtcNow.AddMinutes(-10) });
        await _store.SaveTaskAsync(Record("t-bobs", Bob, FleetTaskStatus.Running) with { OwnerReplicaId = "replica-a", LastHeartbeatUtc = DateTimeOffset.UtcNow });

        var (taskId, error) = await service.SubmitAsync(Alice, new(OnePlan, Model: FleetRunHarness.ModelA));

        Assert.NotNull(taskId);
        Assert.Null(error);
    }

    [Fact]
    public async Task Submit_GlobalCap_CountsTheTasksOtherReplicasRun()
    {
        var service = ServiceOnReplicaB(new FleetOptions { ApprovalDepth = 0, JudgeDepth = -1, MaxConcurrentTasks = 2 });
        await MarkRunningElsewhere(Bob, "t1");
        var (first, firstError) = await service.SubmitAsync(Alice, new(OnePlan, Model: FleetRunHarness.ModelA));
        Assert.NotNull(first); // one elsewhere + this one = 2: the cap is met, not exceeded
        Assert.Null(firstError);

        await MarkRunningElsewhere("carol", "t2");
        var (second, error) = await service.SubmitAsync("dave", new(OnePlan, Model: FleetRunHarness.ModelA));

        Assert.Null(second);
        Assert.Contains("busy", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Submit_GlobalCap_IgnoresThisReplicasOwnMarkers()
    {
        var service = ServiceOnReplicaB(new FleetOptions { ApprovalDepth = 0, JudgeDepth = -1, MaxConcurrentTasks = 1 });

        var (first, _) = await service.SubmitAsync(Alice, new(OnePlan, Model: FleetRunHarness.ModelA));

        // Its own marker is written for the task above; counting it again as "elsewhere" would make the cap 0.5 of a task.
        Assert.NotNull(first);
        var (second, error) = await service.SubmitAsync(Bob, new(OnePlan, Model: FleetRunHarness.ModelA));
        Assert.Null(second);
        Assert.Contains("busy", error, StringComparison.Ordinal);
    }
}