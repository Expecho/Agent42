using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>
/// The grain side of the crash backstop (ADR 0165): the reserved <c>__bgrun</c> reminder is dispatched before the generic reminder path, so
/// a tick runs NO model turn, whatever the run's state. The decision itself (durable heartbeat, idempotent finalise) is
/// <c>BackgroundRunServiceTests.Reconcile_*</c>; the test silos register the declining launcher, so here a tick only has to be inert.
/// </summary>
public sealed class BackgroundRunReminderTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private static Task TickAsync(IAgentGrain agent) => agent.AsReference<Orleans.IRemindable>().ReceiveReminder(BackgroundRunLimits.ReminderName, default);

    [Fact]
    public async Task Reminder_NeverRunsAModelTurn_NorChangesARunningRun()
    {
        var agent = Cluster.GrainFactory.GetGrain<IAgentGrain>("bgrem-running/conv");
        await agent.StartBackgroundRunAsync(new BackgroundRunRecord { RunId = "conv", OriginConversationId = "o", StartedUtc = DateTimeOffset.UtcNow });

        await TickAsync(agent);

        Assert.Empty(await agent.GetHistoryAsync());
        Assert.Equal(BackgroundRunStatus.Running, (await agent.GetBackgroundRunAsync())!.Status);
        Assert.Empty(await agent.GetScheduledPromptsAsync()); // the reserved reminder is never a scheduled prompt
    }

    // ADR 0175 step 11 (reminder tolerance): only the GRAIN side is proved here (the test silos register the declining launcher): the tick is inert
    // however often it repeats, and the clock jump only shows it never reads the clock. The DECISION it hands to the
    // launcher is idempotent too (BackgroundRunServiceTests.Reconcile_* and BackgroundRunRedriveTests.DoubleTick_*).
    [Fact]
    public async Task BackgroundRun_LateAndDoubleTick_Tolerated()
    {
        var agent = Cluster.GrainFactory.GetGrain<IAgentGrain>("bgrem-late/conv");
        await agent.StartBackgroundRunAsync(new BackgroundRunRecord { RunId = "conv", OriginConversationId = "o", StartedUtc = DateTimeOffset.UtcNow });
        Fixture.AdvanceClock(TimeSpan.FromHours(3));

        await TickAsync(agent);
        await TickAsync(agent);

        Assert.Empty(await agent.GetHistoryAsync());
        Assert.Equal(BackgroundRunStatus.Running, (await agent.GetBackgroundRunAsync())!.Status);
    }

    [Fact]
    public async Task Reminder_OnATerminalRunOrANonRun_IsANoOp()
    {
        var done = Cluster.GrainFactory.GetGrain<IAgentGrain>("bgrem-done/conv");
        await done.StartBackgroundRunAsync(new BackgroundRunRecord { RunId = "conv", OriginConversationId = "o", StartedUtc = DateTimeOffset.UtcNow });
        await done.FinishBackgroundRunAsync(BackgroundRunStatus.Completed, null, DateTimeOffset.UtcNow);
        var plain = Cluster.GrainFactory.GetGrain<IAgentGrain>("bgrem-plain/conv");

        await TickAsync(done);
        await TickAsync(plain);

        Assert.Equal(BackgroundRunStatus.Completed, (await done.GetBackgroundRunAsync())!.Status);
        Assert.Empty(await done.GetHistoryAsync());
        Assert.Null(await plain.GetBackgroundRunAsync());
        Assert.Empty(await plain.GetHistoryAsync());
    }
}
