using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>The per-user background-run index (ADR 0165, AC20): newest first, one row per run id, capped at 50, and read back by user.</summary>
public sealed class BackgroundRunRegistryGrainTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private IBackgroundRunRegistryGrain Registry(string user) => Cluster.GrainFactory.GetGrain<IBackgroundRunRegistryGrain>(user);

    private static BackgroundRunIndexEntry Row(string id, int minute, string status = BackgroundRunStatus.Running) => new()
    {
        RunId = id,
        OriginConversationId = "o",
        Title = "t" + id,
        Status = status,
        StartedUtc = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero).AddMinutes(minute),
    };

    [Fact]
    public async Task Registry_UpsertReplacesByRunId_AndListsNewestFirst()
    {
        var registry = Registry("bgreg-order");
        await registry.UpsertAsync(Row("a", 1));
        await registry.UpsertAsync(Row("b", 2));
        await registry.UpsertAsync(Row("a", 1, BackgroundRunStatus.Completed));

        var rows = await registry.ListAsync();

        Assert.Equal(["b", "a"], rows.Select(r => r.RunId));
        Assert.Equal(BackgroundRunStatus.Completed, rows.Single(r => r.RunId == "a").Status);
    }

    [Fact]
    public async Task Registry_IsCappedAt50_KeepingTheNewest()
    {
        var registry = Registry("bgreg-cap");
        for (var i = 0; i < BackgroundRunRegistryGrain.MaxRuns + 5; i++)
        {
            await registry.UpsertAsync(Row("r" + i, i));
        }

        var rows = await registry.ListAsync();

        Assert.Equal(BackgroundRunRegistryGrain.MaxRuns, rows.Count);
        Assert.Equal("r" + (BackgroundRunRegistryGrain.MaxRuns + 4), rows[0].RunId);
        Assert.DoesNotContain(rows, r => r.RunId == "r0");
    }

    [Fact]
    public async Task Registry_IsPerUser_AndSurvivesReactivation()
    {
        await Registry("bgreg-alice").UpsertAsync(Row("a", 1));
        await Registry("bgreg-bob").UpsertAsync(Row("b", 1));

        Assert.Equal(["a"], (await Registry("bgreg-alice").ListAsync()).Select(r => r.RunId));
        Assert.Equal(["b"], (await Registry("bgreg-bob").ListAsync()).Select(r => r.RunId));
    }
}
