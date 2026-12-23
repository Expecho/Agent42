using Agent42.Agents;
using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>
/// The small per-replica guards now hold across replicas (ADR 0177, plan step 15): the replayed signed email, the plain-name email cap and the
/// eval gate. Two objects over the one grain factory stand for two replicas: their process-local state is separate, the grains are shared.
/// The background-run caps and the OAuth refresh are tested beside their own services.
/// </summary>
public sealed class CrossReplicaLimitsTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task MailgunReplay_RejectedAcrossReplicas()
    {
        var a = new MailgunReplayGuard(Cluster.GrainFactory);
        var b = new MailgunReplayGuard(Cluster.GrainFactory);

        Assert.True(await a.TryClaimAsync("tok-1", Now));
        Assert.False(await b.TryClaimAsync("tok-1", Now)); // the replay lands on the other replica
        Assert.False(await a.TryClaimAsync("tok-1", Now));
        Assert.True(await b.TryClaimAsync("tok-2", Now));

        await a.ReleaseAsync("tok-1"); // an unexpected failure gives the token back, so Mailgun's retry is not a replay
        Assert.True(await b.TryClaimAsync("tok-1", Now));
    }

    [Fact]
    public async Task MailgunReplay_ClaimEndsWithTheWindow()
    {
        var guard = new MailgunReplayGuard(Cluster.GrainFactory);
        Assert.True(await guard.TryClaimAsync("tok-expiry", Now));

        Fixture.AdvanceClock(MailgunWebhook.MaxAge + MailgunWebhook.MaxSkew + TimeSpan.FromMinutes(1));

        Assert.True(await guard.TryClaimAsync("tok-expiry", Now)); // the signature itself would be refused as stale by then
    }

    [Fact]
    public async Task MailgunReplay_WithoutASilo_StillGuardsInProcess()
    {
        var guard = new MailgunReplayGuard();

        Assert.True(await guard.TryClaimAsync("tok-local", Now));
        Assert.False(await guard.TryClaimAsync("tok-local", Now));
    }

    [Fact]
    public async Task PlainEmailLimiter_AcrossReplicas()
    {
        var a = new PlainEmailRateLimiter(2, Cluster.GrainFactory);
        var b = new PlainEmailRateLimiter(2, Cluster.GrainFactory);

        Assert.True(await a.TryAcquireAsync("agent-x", Now));
        Assert.True(await b.TryAcquireAsync("agent-x", Now));
        Assert.False(await a.TryAcquireAsync("agent-x", Now)); // the cap is 2 in total, not 2 per replica
        Assert.False(await b.TryAcquireAsync("agent-x", Now));
        Assert.True(await b.TryAcquireAsync("agent-y", Now)); // another agent has its own window

        Fixture.AdvanceClock(TimeSpan.FromMinutes(61));
        Assert.True(await a.TryAcquireAsync("agent-x", Now));
    }

    [Fact]
    public async Task PlainEmailLimiter_ZeroIsUnlimited_AndNoSiloStaysInProcess()
    {
        var unlimited = new PlainEmailRateLimiter(0, Cluster.GrainFactory);
        for (var i = 0; i < 5; i++)
        {
            Assert.True(await unlimited.TryAcquireAsync("agent-z", Now));
        }

        var local = new PlainEmailRateLimiter(1);
        Assert.True(await local.TryAcquireAsync("agent-z", Now));
        Assert.False(await local.TryAcquireAsync("agent-z", Now));
    }

    [Fact]
    public async Task ClusterLease_IsExclusive_ExpiresAndIsReleasedOnlyByItsHolder()
    {
        var lease = Cluster.GrainFactory.GetGrain<IClusterLeaseGrain>("lease-basics");

        Assert.True(await lease.TryAcquireAsync("a", TimeSpan.FromMinutes(5)));
        Assert.True(await lease.TryAcquireAsync("a", TimeSpan.FromMinutes(5))); // the holder retrying
        Assert.False(await lease.TryAcquireAsync("b", TimeSpan.FromMinutes(5)));
        await lease.ReleaseAsync("b");
        Assert.True(await lease.IsHeldAsync());

        Fixture.AdvanceClock(TimeSpan.FromMinutes(6));
        Assert.False(await lease.IsHeldAsync());
        Assert.True(await lease.TryAcquireAsync("b", TimeSpan.FromMinutes(5)));

        await lease.ReleaseAsync("b");
        Assert.False(await lease.IsHeldAsync());
    }
}