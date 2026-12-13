using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans.Core.Internal;

namespace Agent42.Tests;

/// <summary>
/// The per-user byte quota and write budget (ADR 0166 amendment, plan 3 item A). Real grains on the shared cluster; the byte cap is
/// injected small (100 KB) so a test reaches it with a few writes.
/// </summary>
public sealed class CanvasQuotaTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private const long Cap = 100_000;

    private static readonly CanvasAuthor Owner = new("owner", "Owner", CanvasAuthorKind.Owner);

    private sealed record Harness(string User, CanvasService Service, InMemoryCanvasBlobs Blobs, IGrainFactory Factory)
    {
        public ICanvasIndexGrain Index => Factory.GetGrain<ICanvasIndexGrain>(User);

        public async Task<string> NewCanvasAsync()
            => (await Service.CreateCanvasAsync(User, Owner, "Board")).Data!.Id;

        public async Task<CanvasResult<CanvasChange>> AddAsync(string canvas, int bytes, CanvasAuthor? author = null)
            => await Service.AddWidgetAsync(User, author ?? Owner, canvas, "markdown", "w", new string('x', bytes));

        public async Task<CanvasAuthor> NewAgentAsync(string name)
        {
            var registry = Factory.GetGrain<ICanvasAgentRegistryGrain>(User);
            var saved = await registry.MintAsync(new CanvasAgentSpec { Name = name, AllCanvases = true });
            return new CanvasAuthor(saved.Agent!.Id, name, CanvasAuthorKind.Agent);
        }
    }

    private Harness NewHarness(int budgetPerHour = CanvasLimits.MaxWritesPerHourPerUser)
    {
        var blobs = new InMemoryCanvasBlobs();
        var service = new CanvasService(
            new CanvasGrains(Cluster.GrainFactory), blobs, new CanvasEventHub(), new CanvasWriteLimiter(),
            NullLogger<CanvasService>.Instance, new CanvasUserWriteBudget(limit: budgetPerHour), userByteCap: Cap);
        return new Harness("cq-" + Guid.NewGuid().ToString("N"), service, blobs, Cluster.GrainFactory);
    }

    [Fact]
    public async Task OverTheCap_IsRefusedWithoutTruncating_AndTellsTheAgentWhatToDelete()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        Assert.True((await h.AddAsync(canvas, 40_000)).Ok);
        Assert.True((await h.AddAsync(canvas, 40_000)).Ok);
        using var metrics = new MetricCapture();

        var refused = await h.AddAsync(canvas, 40_000);

        Assert.Equal(CanvasOutcome.LimitReached, refused.Status);
        Assert.Contains("Delete or shrink a widget or canvas", refused.Message);
        Assert.Equal(2, h.Blobs.Keys.Count);
        Assert.Equal(80_000, await h.Index.GetTotalBytesAsync());
        Assert.Equal(2, (await h.Service.GetCanvasAsync(h.User, Owner, canvas)).Data!.Widgets.Count);
        Assert.True(metrics.Sum(CanvasMetrics.CapRefusedName, "cap", CanvasMetrics.Caps.UserBytes) >= 1);
    }

    [Fact]
    public async Task ReplacingALog_ChecksTheNetDelta_NotTheWholeNewSize()
    {
        var h = NewHarness();
        // 400 lines of 80 characters: about 32 KB, a log at its cap.
        string Log(char c) => string.Join('\n', Enumerable.Repeat(new string(c, 80), 400));
        var logCanvas = await h.NewCanvasAsync();
        var log = (await h.Service.AddWidgetAsync(h.User, Owner, logCanvas, "log", "w", Log('a'))).Data!.Widget!;
        var fill = await h.NewCanvasAsync();
        Assert.True((await h.AddAsync(fill, 30_000)).Ok);
        Assert.True((await h.AddAsync(fill, 30_000)).Ok);
        // Leave the user 100 bytes under the cap.
        var rest = (int)(Cap - log.ContentBytes - 60_000 - 100);
        Assert.True((await h.AddAsync(fill, rest)).Ok);
        Assert.Equal(Cap - 100, await h.Index.GetTotalBytesAsync());

        var replaced = await h.Service.UpdateWidgetAsync(h.User, Owner, logCanvas, log.Id, null, Log('b'));

        Assert.True(replaced.Ok, replaced.Message);
        Assert.Equal(Cap - 100, await h.Index.GetTotalBytesAsync());
        Assert.Equal(4, h.Blobs.Keys.Count);
    }

    [Fact]
    public async Task DeletingAWidgetOrACanvas_FreesQuota()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var first = (await h.AddAsync(canvas, 40_000)).Data!.Widget!.Id;
        var second = await h.NewCanvasAsync();
        Assert.True((await h.AddAsync(second, 40_000)).Ok);
        Assert.False((await h.AddAsync(canvas, 40_000)).Ok);

        Assert.True((await h.Service.RemoveWidgetAsync(h.User, Owner, canvas, first)).Ok);
        Assert.Equal(40_000, await h.Index.GetTotalBytesAsync());
        Assert.True((await h.AddAsync(canvas, 40_000)).Ok);

        Assert.True((await h.Service.DeleteCanvasAsync(h.User, Owner, second)).Ok);
        Assert.Equal(40_000, await h.Index.GetTotalBytesAsync());
    }

    [Fact]
    public async Task ReplacingContent_CountsTheRetainedRevision_AndAnOversizedReplaceKeepsTheOldContent()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var id = (await h.AddAsync(canvas, 40_000)).Data!.Widget!.Id;

        // The superseded content is kept as a revision, so every replace ADDS its bytes (history counts toward the quota).
        Assert.True((await h.Service.UpdateWidgetAsync(h.User, Owner, canvas, id, null, new string('y', 10_000))).Ok);
        Assert.Equal(50_000, await h.Index.GetTotalBytesAsync());
        Assert.True((await h.Service.UpdateWidgetAsync(h.User, Owner, canvas, id, null, new string('y', 20_000))).Ok);
        Assert.Equal(70_000, await h.Index.GetTotalBytesAsync());
        Assert.True((await h.AddAsync(canvas, 20_000)).Ok);

        var refused = await h.Service.UpdateWidgetAsync(h.User, Owner, canvas, id, null, new string('z', 20_000));

        Assert.Equal(CanvasOutcome.LimitReached, refused.Status);
        Assert.Equal(90_000, await h.Index.GetTotalBytesAsync());
        Assert.Equal(20_000, (await h.Service.ReadWidgetContentAsync(h.User, Owner, canvas, id)).Data!.Content.Length);
    }

    [Fact]
    public async Task TheCounter_SurvivesTheIndexGrainBeingReactivated()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        Assert.True((await h.AddAsync(canvas, 25_000)).Ok);

        await h.Index.AsReference<IGrainManagementExtension>().DeactivateOnIdle();

        Assert.Equal(25_000, await h.Factory.GetGrain<ICanvasIndexGrain>(h.User).GetTotalBytesAsync());
    }

    [Fact]
    public async Task ConcurrentWrites_LeaveAConsistentCounter()
    {
        var h = NewHarness();
        var a = await h.NewCanvasAsync();
        var b = await h.NewCanvasAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => h.AddAsync(i % 2 == 0 ? a : b, 1_000)));

        Assert.All(results, r => Assert.True(r.Ok, r.Message));
        Assert.Equal(20_000, await h.Index.GetTotalBytesAsync());
        Assert.Equal(20_000, await h.Service.ReconcileBytesAsync(h.User));
    }

    [Fact]
    public async Task ADriftedCounter_IsHealed_BeforeAWriteIsRefused_AndByTheUsageRead()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        Assert.True((await h.AddAsync(canvas, 10_000)).Ok);
        await h.Index.SetTotalBytesAsync(Cap - 1);

        Assert.True((await h.AddAsync(canvas, 40_000)).Ok);
        Assert.Equal(50_000, await h.Index.GetTotalBytesAsync());

        await h.Index.SetTotalBytesAsync(7);
        var usage = (await h.Service.GetUsageAsync(h.User)).Data!;
        Assert.Equal((50_000L, Cap, 1, CanvasLimits.MaxCanvasesPerUser), (usage.TotalBytes, usage.MaxBytes, usage.Canvases, usage.MaxCanvases));
        Assert.Equal(50_000, await h.Index.GetTotalBytesAsync());
    }

    [Fact]
    public async Task TheUserBudget_IsSharedByAllOfTheUsersAgents_AndTheOwnerIsExempt()
    {
        var h = NewHarness(budgetPerHour: 3);
        var canvas = await h.NewCanvasAsync();
        var scout = await h.NewAgentAsync("Scout");
        var clerk = await h.NewAgentAsync("Clerk");
        using var metrics = new MetricCapture();

        Assert.True((await h.AddAsync(canvas, 10, scout)).Ok);
        Assert.True((await h.AddAsync(canvas, 10, scout)).Ok);
        Assert.True((await h.AddAsync(canvas, 10, clerk)).Ok);

        Assert.Equal(CanvasOutcome.RateLimited, (await h.AddAsync(canvas, 10, clerk)).Status);
        Assert.Equal(CanvasOutcome.RateLimited, (await h.AddAsync(canvas, 10, scout)).Status);
        Assert.True((await h.AddAsync(canvas, 10)).Ok);
        Assert.True(metrics.Sum(CanvasMetrics.UserBudgetRejectedName) >= 2);
    }

    [Fact]
    public void TheBudgetWindow_IsPerUser_AndSlidesOverAnHour()
    {
        var clock = new ManualTime();
        var budget = new CanvasUserWriteBudget(clock, limit: 1);

        Assert.True(budget.TryAcquire("u1"));
        Assert.False(budget.TryAcquire("u1"));
        Assert.True(budget.TryAcquire("u2"));
        clock.Advance(TimeSpan.FromMinutes(61));
        Assert.True(budget.TryAcquire("u1"));
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class MetricCapture : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<(string Name, long Value, Dictionary<string, object?> Tags)> _measurements = [];

        public MetricCapture()
        {
            RuntimeHelpers.RunClassConstructor(typeof(CanvasMetrics).TypeHandle);
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Name.StartsWith("canvas.", StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                lock (_measurements)
                {
                    _measurements.Add((instrument.Name, value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value)));
                }
            });
            _listener.Start();
        }

        public long Sum(string name, string? tag = null, string? tagValue = null)
        {
            lock (_measurements)
            {
                return _measurements
                    .Where(m => m.Name == name && (tag is null || Equals(m.Tags.GetValueOrDefault(tag), tagValue)))
                    .Sum(m => m.Value);
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
