using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans.Core.Internal;
using Orleans.Runtime;
using Orleans.Storage;

namespace Agent42.Tests;

/// <summary>
/// The idle canvas retention sweep (ADR 0166 amendment, plan 3 item B), modelled on <c>AgentRetentionSweepTests</c>: opt-in per canvas
/// and OFF by default, one reserved per-user reminder on the index grain, a delete that is exactly the Delete button's, and a sweep that
/// spares share-linked, recently written, opted-out and legacy (no timestamp) canvases. The clock is the shared test clock the grains
/// stamp with; the service reads the same one. Ticks are driven directly (<c>ReceiveReminder("__canvassweep", ...)</c>).
/// </summary>
public sealed class CanvasRetentionSweepTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private static readonly CanvasAuthor Owner = new("owner", "Owner", CanvasAuthorKind.Owner);

    private sealed record Harness(string User, CanvasService Service, InMemoryCanvasBlobs Blobs, IGrainFactory Factory)
    {
        public ICanvasIndexGrain Index => Factory.GetGrain<ICanvasIndexGrain>(User);

        public async Task<string> NewCanvasAsync(string title = "Board", int bytes = 100)
        {
            var id = (await Service.CreateCanvasAsync(User, Owner, title)).Data!.Id;
            if (bytes > 0)
            {
                Assert.True((await Service.AddWidgetAsync(User, Owner, id, "markdown", "w", new string('x', bytes))).Ok);
            }

            return id;
        }

        public async Task<bool> ListedAsync(string canvasId) => (await Index.ListAsync()).Any(c => c.Id == canvasId);

        public async Task<bool> ExistsAsync(string canvasId) => (await Factory.GetGrain<ICanvasGrain>(CanvasKeys.GrainKey(User, canvasId)).GetAsync()).Exists;
    }

    private Harness NewHarness(ICanvasBlobs? blobs = null)
    {
        var memory = new InMemoryCanvasBlobs();
        var clock = Cluster.GetSiloServiceProvider(Cluster.Silos[0].SiloAddress).GetRequiredService<TimeProvider>();
        var service = new CanvasService(
            new CanvasGrains(Cluster.GrainFactory), blobs ?? memory, new CanvasEventHub(), new CanvasWriteLimiter(),
            NullLogger<CanvasService>.Instance, clock: clock);
        return new Harness("cr-" + Guid.NewGuid().ToString("N"), service, memory, Cluster.GrainFactory);
    }

    private static Task TickAsync(ICanvasIndexGrain index)
        => index.AsReference<IRemindable>().ReceiveReminder(CanvasRetentionLimits.SweepReminderName, default);

    private async Task SetRetentionAsync(Harness h, string canvasId, int days)
        => Assert.True((await h.Service.SetRetentionAsync(h.User, Owner, canvasId, days)).Ok);

    private async Task<List<string>> ReminderNamesAsync(IGrain grain)
    {
        var table = Cluster.GetSiloServiceProvider(Cluster.Silos[0].SiloAddress).GetRequiredService<IReminderTable>();
        return [.. (await table.ReadRows(grain.GetGrainId())).Reminders.Select(r => r.ReminderName)];
    }

    // Rewrites a grain's STORED state while it is deactivated, to reach states the API cannot produce (a canvas from before the
    // timestamp existed, a reminder left behind with no preset).
    private async Task RewriteStoredAsync<T>(IGrain grain, string stateName, Action<T> change)
        where T : class, new()
    {
        await grain.AsReference<IGrainManagementExtension>().DeactivateOnIdle();
        var storage = Cluster.GetSiloServiceProvider(Cluster.Silos[0].SiloAddress).GetRequiredKeyedService<IGrainStorage>(AgentGrain.StorageProviderName);
        var state = new GrainState<T>(new T());
        await storage.ReadStateAsync(stateName, grain.GetGrainId(), state);
        change(state.State!);
        await storage.WriteStateAsync(stateName, grain.GetGrainId(), state);
    }

    // AC4: retention is OFF by default. A new canvas has no preset, no reminder exists, and a sweep over years of idleness deletes nothing.
    [Fact]
    public async Task Default_IsOff_AndNeverSweeps()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();

        Assert.Equal(0, (await h.Index.GetAsync(id))!.RetentionDays);
        Assert.Empty(await ReminderNamesAsync(h.Index));

        Fixture.AdvanceClock(TimeSpan.FromDays(3650));

        Assert.Equal(0, await h.Service.SweepIdleAsync(h.User));
        Assert.True(await h.ExistsAsync(id));
        Assert.True(await h.ListedAsync(id));
    }

    // AC3: an idle opted-in canvas goes with its blobs, its index row and its bytes; another of the same user is untouched.
    [Fact]
    public async Task IdleCanvas_IsDeleted_WithBlobsIndexRowAndQuotaDelta()
    {
        var h = NewHarness();
        var idle = await h.NewCanvasAsync("Idle", bytes: 300);
        var other = await h.NewCanvasAsync("Other", bytes: 50);
        await SetRetentionAsync(h, idle, 30);
        var otherBlobs = h.Blobs.Keys.Where(k => k.Contains(other, StringComparison.Ordinal)).ToList();
        Assert.Equal(350, await h.Index.GetTotalBytesAsync());
        Fixture.AdvanceClock(TimeSpan.FromDays(31));
        using var metrics = new MetricCapture();

        Assert.Equal(1, await h.Service.SweepIdleAsync(h.User));

        Assert.False(await h.ExistsAsync(idle));
        Assert.False(await h.ListedAsync(idle));
        Assert.True(await h.ListedAsync(other));
        Assert.Equal(otherBlobs, h.Blobs.Keys);
        Assert.Equal(50, await h.Index.GetTotalBytesAsync());
        Assert.Null(await Cluster.GrainFactory.GetGrain<IUserCanvasSharesGrain>(h.User).GetAsync(idle));
        Assert.Equal(1, metrics.Sum(CanvasMetrics.RetentionDeletedName, "reason", "idle"));
    }

    // AC3: the window is the preset's: 29 idle days under a 30-day preset keeps the canvas, 31 deletes it; 90 and 365 are longer.
    [Theory]
    [InlineData(30, 29, true)]
    [InlineData(30, 31, false)]
    [InlineData(90, 60, true)]
    [InlineData(365, 100, true)]
    [InlineData(365, 366, false)]
    public async Task TheWindow_IsThePresetsNumberOfDays(int preset, int idleDays, bool kept)
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        await SetRetentionAsync(h, id, preset);
        Fixture.AdvanceClock(TimeSpan.FromDays(idleDays));

        await h.Service.SweepIdleAsync(h.User);

        Assert.Equal(kept, await h.ExistsAsync(id));
    }

    // AC3: a canvas with a share link is in use, so it is kept; once the link is stopped the next sweep takes it.
    [Fact]
    public async Task ShareLinkedCanvas_IsKept_UntilTheLinkIsStopped()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        await SetRetentionAsync(h, id, 30);
        Assert.True((await h.Service.EnableShareAsync(h.User, id, includeHtmlAndImages: false)).Ok);
        Fixture.AdvanceClock(TimeSpan.FromDays(60));

        Assert.Equal(0, await h.Service.SweepIdleAsync(h.User));
        Assert.True(await h.ExistsAsync(id));

        Assert.True((await h.Service.StopShareAsync(h.User, id)).Ok);

        Assert.Equal(1, await h.Service.SweepIdleAsync(h.User));
        Assert.False(await h.ExistsAsync(id));
    }

    // AC3: any committed write moves the window (a widget write here), so a canvas in use is never swept.
    [Fact]
    public async Task RecentlyWrittenCanvas_IsKept()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        await SetRetentionAsync(h, id, 30);
        Fixture.AdvanceClock(TimeSpan.FromDays(25));
        Assert.True((await h.Service.AddWidgetAsync(h.User, Owner, id, "markdown", "fresh", "new")).Ok);
        Fixture.AdvanceClock(TimeSpan.FromDays(25));

        Assert.Equal(0, await h.Service.SweepIdleAsync(h.User));
        Assert.True(await h.ExistsAsync(id));

        Fixture.AdvanceClock(TimeSpan.FromDays(10));

        Assert.Equal(1, await h.Service.SweepIdleAsync(h.User));
    }

    // AC3: a canvas stored before the timestamp existed has an UNKNOWN last write, and unknown is left alone (as the chat sweep does).
    [Fact]
    public async Task LegacyCanvas_WithoutATimestamp_IsKept_UntilItsNextWrite()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        await SetRetentionAsync(h, id, 30);
        await RewriteStoredAsync<CanvasState>(Cluster.GrainFactory.GetGrain<ICanvasGrain>(CanvasKeys.GrainKey(h.User, id)), "canvas", s => s.LastWriteUtc = default);
        Fixture.AdvanceClock(TimeSpan.FromDays(3650));

        Assert.Equal(0, await h.Service.SweepIdleAsync(h.User));
        Assert.True(await h.ExistsAsync(id));

        Assert.True((await h.Service.AddWidgetAsync(h.User, Owner, id, "markdown", "touch", "x")).Ok);
        Fixture.AdvanceClock(TimeSpan.FromDays(31));

        Assert.Equal(1, await h.Service.SweepIdleAsync(h.User));
    }

    // AC3: a write in flight holds the canvas lock; the sweep skips that canvas instead of deleting it under the writer.
    [Fact]
    public async Task Sweep_SkipsACanvasWhileAWriteIsInFlight()
    {
        var gated = new GatedBlobs();
        var h = NewHarness(gated);
        var id = await h.NewCanvasAsync(bytes: 0);
        await SetRetentionAsync(h, id, 30);
        Fixture.AdvanceClock(TimeSpan.FromDays(31));
        gated.Hold = new TaskCompletionSource();
        var write = h.Service.AddWidgetAsync(h.User, Owner, id, "markdown", "w", "in flight");
        await gated.Reached.Task;

        Assert.Equal(0, await h.Service.SweepIdleAsync(h.User));
        Assert.True(await h.ExistsAsync(id));

        gated.Hold.SetResult();

        Assert.True((await write).Ok);
        Assert.Single((await h.Service.GetCanvasAsync(h.User, Owner, id)).Data!.Widgets);
        Assert.Equal(0, await h.Service.SweepIdleAsync(h.User));
    }

    // Dangling ids: an index row whose canvas is gone (a delete that stopped half way) is cleaned by the next sweep.
    [Fact]
    public async Task DanglingIndexRow_IsCleaned()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync(bytes: 0);
        await SetRetentionAsync(h, id, 30);
        await Cluster.GrainFactory.GetGrain<ICanvasGrain>(CanvasKeys.GrainKey(h.User, id)).DeleteAllAsync();
        Assert.True(await h.ListedAsync(id));
        using var metrics = new MetricCapture();

        Assert.Equal(1, await h.Service.SweepIdleAsync(h.User));

        Assert.False(await h.ListedAsync(id));
        Assert.Equal(1, metrics.Sum(CanvasMetrics.RetentionDeletedName, "reason", "dangling"));
        Assert.Empty(await ReminderNamesAsync(h.Index));
    }

    // The preset is the owner's alone and only a preset (or 0) is stored.
    [Fact]
    public async Task SetRetention_IsOwnerOnly_AndRefusesANonPreset()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync(bytes: 0);
        var registry = Cluster.GrainFactory.GetGrain<ICanvasAgentRegistryGrain>(h.User);
        var saved = await registry.MintAsync(new CanvasAgentSpec { Name = "Scout", AllCanvases = true });
        var agent = new CanvasAuthor(saved.Agent!.Id, "Scout", CanvasAuthorKind.Agent);

        Assert.Equal(CanvasOutcome.Forbidden, (await h.Service.SetRetentionAsync(h.User, agent, id, 30)).Status);
        Assert.Equal(CanvasOutcome.Invalid, (await h.Service.SetRetentionAsync(h.User, Owner, id, 45)).Status);
        Assert.Equal(CanvasOutcome.Invalid, (await h.Service.SetRetentionAsync(h.User, Owner, id, -1)).Status);
        Assert.Equal(CanvasOutcome.NotFound, (await h.Service.SetRetentionAsync(h.User, Owner, "nope", 30)).Status);
        Assert.Equal(0, (await h.Index.GetAsync(id))!.RetentionDays);

        var ok = await h.Service.SetRetentionAsync(h.User, Owner, id, 90);

        Assert.Equal(90, ok.Data!.RetentionDays);
        Assert.Equal(90, (await h.Service.ListCanvasesAsync(h.User, Owner)).Data!.Single().RetentionDays);
    }

    // H2: the reminder is state-driven. Registered by the first preset, gone when the last one is cleared or its canvas deleted.
    [Fact]
    public async Task TheReminder_IsRegisteredWhileAnyCanvasHasAPreset_AndGoneWhenNoneDoes()
    {
        var h = NewHarness();
        var a = await h.NewCanvasAsync(bytes: 0);
        var b = await h.NewCanvasAsync(bytes: 0);
        Assert.Empty(await ReminderNamesAsync(h.Index));

        await SetRetentionAsync(h, a, 30);
        await SetRetentionAsync(h, b, 365);
        Assert.Equal([CanvasRetentionLimits.SweepReminderName], await ReminderNamesAsync(h.Index));

        await SetRetentionAsync(h, a, 0);
        Assert.Equal([CanvasRetentionLimits.SweepReminderName], await ReminderNamesAsync(h.Index));

        Assert.True((await h.Service.DeleteCanvasAsync(h.User, Owner, b)).Ok);
        Assert.Empty(await ReminderNamesAsync(h.Index));
    }

    // H2: a tick with a preset asks the port to start, for THIS user; it never deletes on the tick itself.
    [Fact]
    public async Task Tick_WithAPreset_AsksThePortToStart_AndDeletesNothingItself()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync(bytes: 0);
        await SetRetentionAsync(h, id, 30);
        Fixture.AdvanceClock(TimeSpan.FromDays(60));

        await TickAsync(h.Index);

        Assert.Equal([h.User], Started);
        Assert.True(await h.ExistsAsync(id));
    }

    // ADR 0175 step 11 (reminder tolerance): a sweep that runs long after the window and a duplicate of it delete the canvas once and the second
    // finds nothing (the index row and quota are already gone); two sweeps on two replicas are the same call twice.
    [Fact]
    public async Task CanvasSweep_LateAndDoubleTick_Tolerated()
    {
        var h = NewHarness();
        var idle = await h.NewCanvasAsync("Idle", bytes: 300);
        await SetRetentionAsync(h, idle, 30);
        Fixture.AdvanceClock(TimeSpan.FromDays(200));

        Assert.Equal(1, await h.Service.SweepIdleAsync(h.User));
        Assert.Equal(0, await h.Service.SweepIdleAsync(h.User));

        Assert.False(await h.ListedAsync(idle));
        Assert.Equal(0, await h.Index.GetTotalBytesAsync());
    }

    // H2: a stale tick (no preset left, e.g. a failed unregister) unregisters itself and does not ask for a sweep.
    [Fact]
    public async Task StaleTick_UnregistersItself()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync(bytes: 0);
        await SetRetentionAsync(h, id, 30);
        await RewriteStoredAsync<CanvasIndexState>(h.Index, "canvas-index", s => s.Canvases.ForEach(c => c.RetentionDays = 0));
        Assert.Equal([CanvasRetentionLimits.SweepReminderName], await ReminderNamesAsync(h.Index));

        await TickAsync(h.Index);

        Assert.Empty(await ReminderNamesAsync(h.Index));
        Assert.Empty(Started);
    }

    // A tick for another reminder name on the index grain is ignored.
    [Fact]
    public async Task ATickForAnotherReminder_IsIgnored()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync(bytes: 0);
        await SetRetentionAsync(h, id, 30);

        await h.Index.AsReference<IRemindable>().ReceiveReminder("something-else", default);

        Assert.Empty(Started);
    }

    // A host without the port ticks harmlessly: nothing is deleted, nothing is unregistered. (A grain built by hand with no services.)
    [Fact]
    public async Task MissingPort_IsHarmless()
    {
        var state = new FakeIndexState();
        state.State.Canvases.Add(new CanvasIndexEntry { Id = "c1", RetentionDays = 30 });
        var grain = new CanvasIndexGrain(state, sweeper: null);

        await grain.ReceiveReminder(CanvasRetentionLimits.SweepReminderName, default);

        Assert.Equal(30, Assert.Single(state.State.Canvases).RetentionDays);
        Assert.Equal(0, state.Writes);
    }

    // The real port: a start request sweeps off the caller's turn, and a second request while one runs is dropped.
    [Fact]
    public async Task TheSweeperPort_RunsTheSweepOffTheTick_AndDropsAnOverlappingRequest()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        await SetRetentionAsync(h, id, 30);
        Fixture.AdvanceClock(TimeSpan.FromDays(31));
        var sweeper = new CanvasSweeper(h.Service, NullLogger<CanvasSweeper>.Instance);

        sweeper.StartSweep(h.User);
        sweeper.StartSweep(h.User);
        await sweeper.WhenIdleAsync(h.User);

        Assert.False(await h.ExistsAsync(id));
        Assert.False(await h.ListedAsync(id));
        Assert.Empty(h.Blobs.Keys);
    }

    // Every silo has its own recorder and the index grain may activate on any, so read them all.
    private IReadOnlyList<string> Started
        => [.. Cluster.Silos.SelectMany(s => Cluster.GetSiloServiceProvider(s.SiloAddress).GetRequiredService<RecordingCanvasSweeper>().Started)];

    private sealed class FakeIndexState : IPersistentState<CanvasIndexState>
    {
        public CanvasIndexState State { get; set; } = new();

        public string Etag => "";

        public bool RecordExists => true;

        public int Writes { get; private set; }

        public Task ClearStateAsync() => Task.CompletedTask;

        public Task WriteStateAsync()
        {
            Writes++;
            return Task.CompletedTask;
        }

        public Task ReadStateAsync() => Task.CompletedTask;
    }

    // Blobs that can hold a put open, so a write can be caught "in flight" while it owns the canvas lock.
    private sealed class GatedBlobs : ICanvasBlobs
    {
        private readonly InMemoryCanvasBlobs _inner = new();

        public TaskCompletionSource? Hold { get; set; }

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default) => _inner.GetAsync(key, cancellationToken);

        public async Task PutAsync(string key, byte[] content, CancellationToken cancellationToken = default)
        {
            if (Hold is { } hold)
            {
                Reached.TrySetResult();
                await hold.Task;
            }

            await _inner.PutAsync(key, content, cancellationToken);
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) => _inner.DeleteAsync(key, cancellationToken);

        public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default) => _inner.DeleteByPrefixAsync(prefix, cancellationToken);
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

        public long Sum(string name, string tag, string tagValue)
        {
            lock (_measurements)
            {
                return _measurements.Where(m => m.Name == name && Equals(m.Tags.GetValueOrDefault(tag), tagValue)).Sum(m => m.Value);
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
