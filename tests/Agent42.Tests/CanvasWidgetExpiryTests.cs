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
/// Widget expiry (ADR 0166 amendment): an opt-in, per-widget "remove after N hours" that the existing <c>__canvassweep</c> reminder
/// enforces. Default is NO expiry, a content write slides the deadline, setting a TTL arms it at once, and the sweep removes exactly
/// what is due under the canvas lock without moving the idle clock. The test clock is the shared one the grains stamp with; the
/// service reads the same one. The sweep is driven directly (<c>SweepIdleAsync</c>) or through a tick.
/// </summary>
public sealed class CanvasWidgetExpiryTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private static readonly CanvasAuthor Owner = new("owner", "Owner", CanvasAuthorKind.Owner);

    private const string Choice = """{"prompt":"Deploy 1.4 to prod?","type":"choice","choices":[{"id":"yes","label":"Yes"},{"id":"no","label":"No"}],"expiresInMinutes":60}""";

    private sealed record Harness(string User, CanvasService Service, InMemoryCanvasBlobs Blobs, CanvasEventHub Hub, IGrainFactory Factory)
    {
        public ICanvasIndexGrain Index => Factory.GetGrain<ICanvasIndexGrain>(User);

        public ICanvasGrain Grain(string canvasId) => Factory.GetGrain<ICanvasGrain>(CanvasKeys.GrainKey(User, canvasId));

        public async Task<string> NewCanvasAsync(string title = "Board") => (await Service.CreateCanvasAsync(User, Owner, title)).Data!.Id;

        public async Task<CanvasWidgetRecord> AddAsync(string canvasId, string title, string content = "hello", int hours = 0, CanvasAuthor? author = null)
        {
            var added = await Service.AddWidgetAsync(User, author ?? Owner, canvasId, "markdown", title, content, expireAfterHours: hours);
            Assert.True(added.Ok, added.Message);
            return added.Data!.Widget!;
        }

        public async Task<List<string>> WidgetTitlesAsync(string canvasId) => [.. (await Grain(canvasId).GetAsync()).Widgets.Select(w => w.Title)];

        public async Task<CanvasWidgetRecord> WidgetAsync(string canvasId, string widgetId) => (await Grain(canvasId).GetAsync()).Widgets.Single(w => w.Id == widgetId);
    }

    private Harness NewHarness(ICanvasGrains? grains = null)
    {
        var blobs = new InMemoryCanvasBlobs();
        var hub = new CanvasEventHub();
        var clock = Cluster.GetSiloServiceProvider(Cluster.Silos[0].SiloAddress).GetRequiredService<TimeProvider>();
        var service = new CanvasService(
            grains ?? new CanvasGrains(Cluster.GrainFactory), blobs, hub, new CanvasWriteLimiter(), NullLogger<CanvasService>.Instance, clock: clock);
        return new Harness("we-" + Guid.NewGuid().ToString("N"), service, blobs, hub, Cluster.GrainFactory);
    }

    private async Task<CanvasAuthor> MintAgentAsync(Harness h, string name)
    {
        var saved = await Cluster.GrainFactory.GetGrain<ICanvasAgentRegistryGrain>(h.User).MintAsync(new CanvasAgentSpec { Name = name, AllCanvases = true });
        return new CanvasAuthor(saved.Agent!.Id, name, CanvasAuthorKind.Agent);
    }

    // A grain's STORED state, read from the provider (a deactivated read), for fields the API does not expose.
    private async Task<T> ReadStoredAsync<T>(IGrain grain, string stateName)
        where T : class, new()
    {
        var storage = Cluster.GetSiloServiceProvider(Cluster.Silos[0].SiloAddress).GetRequiredKeyedService<IGrainStorage>(AgentGrain.StorageProviderName);
        var state = new GrainState<T>(new T());
        await storage.ReadStateAsync(stateName, grain.GetGrainId(), state);
        return state.State!;
    }

    // AC1: no TTL, no expiry, whatever the age. No reminder is even registered for a user who never asked.
    [Fact]
    public async Task NoTtl_IsNeverRemoved()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var widget = await h.AddAsync(id, "plain");

        Assert.Equal(0, widget.ExpireAfterHours);
        Assert.Equal(default, widget.RemoveAfterUtc);
        Assert.Equal(default, (await h.Index.GetAsync(id))!.NextWidgetExpiryUtc);

        Fixture.AdvanceClock(TimeSpan.FromDays(3650));

        Assert.Equal(0, await h.Service.SweepIdleAsync(h.User));
        Assert.Equal(["plain"], await h.WidgetTitlesAsync(id));
    }

    // AC2: not removed before the deadline; removed after it with its blobs, retained history and bytes; the others stay.
    [Fact]
    public async Task Expired_Widget_IsRemoved_AndBytesFreed()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var keep = await h.AddAsync(id, "keep", new string('k', 50));
        var temp = await h.AddAsync(id, "temp", new string('a', 100), hours: 1);
        Assert.True((await h.Service.UpdateWidgetAsync(h.User, Owner, id, temp.Id, null, new string('b', 200))).Ok);
        var tempBlobs = h.Blobs.Keys.Where(k => k.Contains(temp.Id, StringComparison.Ordinal)).ToList();
        Assert.Equal(2, tempBlobs.Count);
        Assert.Equal(350, await h.Index.GetTotalBytesAsync());
        await using var live = (await h.Service.SubscribeAsync(h.User, Owner, id)).Data!;
        using var metrics = new MetricCapture();

        Fixture.AdvanceClock(TimeSpan.FromMinutes(30));
        await h.Service.SweepIdleAsync(h.User);
        Assert.Equal(["keep", "temp"], await h.WidgetTitlesAsync(id));

        Fixture.AdvanceClock(TimeSpan.FromMinutes(31));
        Assert.Equal(0, await h.Service.SweepIdleAsync(h.User));

        Assert.Equal(["keep"], await h.WidgetTitlesAsync(id));
        Assert.Equal(h.Blobs.Keys.Where(k => k.Contains(keep.Id, StringComparison.Ordinal)).ToList(), h.Blobs.Keys);
        Assert.Equal(50, await h.Index.GetTotalBytesAsync());
        Assert.Equal(1, metrics.Sum(CanvasMetrics.WidgetExpiredName));
        Assert.Equal(default, (await h.Index.GetAsync(id))!.NextWidgetExpiryUtc);

        Assert.True((await h.Service.DeleteCanvasAsync(h.User, Owner, id)).Ok);
        var removed = (await Read(live)).Single(e => e.Type == CanvasEventTypes.WidgetRemoved);
        Assert.Equal(temp.Id, removed.WidgetId);
    }

    // AC3: a content write slides the deadline; a title edit or a move does not.
    [Fact]
    public async Task ContentWrite_Slides_TitleAndMove_DoNot()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var edited = await h.AddAsync(id, "edited", hours: 2);
        var written = await h.AddAsync(id, "written", hours: 2);

        Fixture.AdvanceClock(TimeSpan.FromMinutes(90));
        Assert.True((await h.Service.UpdateWidgetAsync(h.User, Owner, id, edited.Id, "renamed", null)).Ok);
        Assert.True((await h.Service.MoveWidgetAsync(h.User, Owner, id, edited.Id, new CanvasPlacement { X = 0, Y = 40 })).Ok);
        Assert.True((await h.Service.UpdateWidgetAsync(h.User, Owner, id, written.Id, null, "fresh")).Ok);
        Assert.Equal(edited.RemoveAfterUtc, (await h.WidgetAsync(id, edited.Id)).RemoveAfterUtc);
        Assert.True((await h.WidgetAsync(id, written.Id)).RemoveAfterUtc > written.RemoveAfterUtc);

        Fixture.AdvanceClock(TimeSpan.FromMinutes(40));
        await h.Service.SweepIdleAsync(h.User);

        Assert.Equal(["written"], await h.WidgetTitlesAsync(id));

        Fixture.AdvanceClock(TimeSpan.FromMinutes(81));
        await h.Service.SweepIdleAsync(h.User);

        Assert.Empty(await h.WidgetTitlesAsync(id));
    }

    // AC4: setting a TTL on an existing widget arms it at once; 0 clears both fields; out of range is Invalid; it counts as a write.
    [Fact]
    public async Task Set_Arms_Immediately_Clear_And_Validate()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var widget = await h.AddAsync(id, "later");
        Fixture.AdvanceClock(TimeSpan.FromMinutes(10));
        var revBefore = (await h.Grain(id).GetAsync()).Rev;
        await using var live = (await h.Service.SubscribeAsync(h.User, Owner, id)).Data!;

        var set = await h.Service.SetWidgetExpiryAsync(h.User, Owner, id, widget.Id, 3);

        Assert.True(set.Ok, set.Message);
        Assert.True(set.Data!.Rev > revBefore);
        var armed = await h.WidgetAsync(id, widget.Id);
        Assert.Equal(3, armed.ExpireAfterHours);
        Assert.True(armed.RemoveAfterUtc > default(DateTimeOffset));
        Assert.Equal(armed.RemoveAfterUtc, (await h.Index.GetAsync(id))!.NextWidgetExpiryUtc);
        Assert.Equal(CanvasOutcome.Invalid, (await h.Service.SetWidgetExpiryAsync(h.User, Owner, id, widget.Id, -1)).Status);
        Assert.Equal(CanvasOutcome.Invalid, (await h.Service.SetWidgetExpiryAsync(h.User, Owner, id, widget.Id, CanvasWidgetExpiryLimits.MaxHours + 1)).Status);
        Assert.Equal(CanvasOutcome.NotFound, (await h.Service.SetWidgetExpiryAsync(h.User, Owner, id, "nope", 3)).Status);
        Assert.Equal(3, (await h.WidgetAsync(id, widget.Id)).ExpireAfterHours);

        Assert.True((await h.Service.SetWidgetExpiryAsync(h.User, Owner, id, widget.Id, CanvasWidgetExpiryLimits.MaxHours)).Ok);
        Assert.True((await h.Service.SetWidgetExpiryAsync(h.User, Owner, id, widget.Id, 0)).Ok);

        var cleared = await h.WidgetAsync(id, widget.Id);
        Assert.Equal(0, cleared.ExpireAfterHours);
        Assert.Equal(default, cleared.RemoveAfterUtc);

        Assert.True((await h.Service.DeleteCanvasAsync(h.User, Owner, id)).Ok);
        Assert.Equal(3, (await Read(live)).Count(e => e.Type == CanvasEventTypes.WidgetUpdated));
    }

    // AC5: a question has its own deadline and an agent may be waiting on it, so it cannot carry a TTL, on creation or after.
    [Fact]
    public async Task Question_Refuses_Ttl()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var agent = await MintAgentAsync(h, "Scout");

        var refused = await h.Service.AddWidgetAsync(h.User, agent, id, "question", "Deploy?", Choice, expireAfterHours: 5);

        Assert.Equal(CanvasOutcome.Invalid, refused.Status);
        var asked = await h.Service.AddWidgetAsync(h.User, agent, id, "question", "Deploy?", Choice);
        Assert.True(asked.Ok, asked.Message);
        Assert.Equal(CanvasOutcome.Invalid, (await h.Service.SetWidgetExpiryAsync(h.User, agent, id, asked.Data!.Widget!.Id, 5)).Status);
        Assert.Equal(CanvasOutcome.Ok, (await h.Service.AddWidgetAsync(h.User, agent, id, "question", "Again?", Choice, expireAfterHours: 0)).Status);
        Assert.Equal(default, (await h.Index.GetAsync(id))!.NextWidgetExpiryUtc);
    }

    // AC6: an agent sets or clears only its own widget's TTL; the owner any.
    [Fact]
    public async Task Authorship_Rules()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var scout = await MintAgentAsync(h, "Scout");
        var other = await MintAgentAsync(h, "Other");
        var mine = await h.AddAsync(id, "mine", author: scout, hours: 4);
        var theirs = await h.AddAsync(id, "theirs", author: other);

        Assert.Equal(CanvasOutcome.Forbidden, (await h.Service.SetWidgetExpiryAsync(h.User, scout, id, theirs.Id, 4)).Status);
        Assert.Equal(0, (await h.WidgetAsync(id, theirs.Id)).ExpireAfterHours);
        Assert.True((await h.Service.SetWidgetExpiryAsync(h.User, scout, id, mine.Id, 8)).Ok);
        Assert.Equal(8, (await h.WidgetAsync(id, mine.Id)).ExpireAfterHours);
        Assert.True((await h.Service.SetWidgetExpiryAsync(h.User, scout, id, mine.Id, 0)).Ok);
        Assert.Equal(0, (await h.WidgetAsync(id, mine.Id)).ExpireAfterHours);

        Assert.True((await h.Service.SetWidgetExpiryAsync(h.User, Owner, id, theirs.Id, 24)).Ok);
        Assert.Equal(24, (await h.WidgetAsync(id, theirs.Id)).ExpireAfterHours);
        Assert.Equal(CanvasOutcome.Invalid, (await h.Service.AddWidgetAsync(h.User, scout, id, "markdown", "bad", "x", expireAfterHours: -2)).Status);
    }

    // AC7: a write in flight holds the canvas lock; the sweep skips that canvas this tick and the next one removes the widget.
    [Fact]
    public async Task LockedCanvas_IsSkipped_ThenSwept()
    {
        var gated = new GatedBlobs();
        var h = NewHarness();
        var service = new CanvasService(
            new CanvasGrains(Cluster.GrainFactory), gated, h.Hub, new CanvasWriteLimiter(), NullLogger<CanvasService>.Instance,
            clock: Cluster.GetSiloServiceProvider(Cluster.Silos[0].SiloAddress).GetRequiredService<TimeProvider>());
        var id = (await service.CreateCanvasAsync(h.User, Owner, "Board")).Data!.Id;
        Assert.True((await service.AddWidgetAsync(h.User, Owner, id, "markdown", "temp", "x", expireAfterHours: 1)).Ok);
        Fixture.AdvanceClock(TimeSpan.FromHours(2));
        gated.Hold = new TaskCompletionSource();
        var write = service.AddWidgetAsync(h.User, Owner, id, "markdown", "other", "in flight");
        await gated.Reached.Task;

        await service.SweepIdleAsync(h.User);
        Assert.Equal(["temp"], await h.WidgetTitlesAsync(id));

        gated.Hold.SetResult();
        Assert.True((await write).Ok);
        await service.SweepIdleAsync(h.User);

        Assert.Equal(["other"], await h.WidgetTitlesAsync(id));
    }

    // AC8: the grain re-checks the deadline itself, so a TTL slid or cleared since the caller listed the canvas wins.
    [Fact]
    public async Task Recheck_UnderLock_Wins()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var widget = await h.AddAsync(id, "temp", hours: 1);
        var due = widget.RemoveAfterUtc.AddMinutes(1);
        Fixture.AdvanceClock(TimeSpan.FromMinutes(30));
        Assert.True((await h.Service.UpdateWidgetAsync(h.User, Owner, id, widget.Id, null, "slid")).Ok);

        var early = await h.Grain(id).ExpireWidgetsAsync(due);

        Assert.True(early.Ok);
        Assert.Empty(early.RemovedWidgetIds);
        Assert.Equal(["temp"], await h.WidgetTitlesAsync(id));

        Assert.True((await h.Service.SetWidgetExpiryAsync(h.User, Owner, id, widget.Id, 0)).Ok);
        var cleared = await h.Grain(id).ExpireWidgetsAsync(due.AddDays(30));

        Assert.Empty(cleared.RemovedWidgetIds);
        Assert.Equal(default, cleared.NextWidgetExpiryUtc);
        Assert.Equal(["temp"], await h.WidgetTitlesAsync(id));
    }

    // AC15: a system removal is nobody's write, so a canvas with a retention preset and expiring tiles still goes idle on time.
    [Fact]
    public async Task Expiry_Does_Not_Reset_Idle_Clock()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        Assert.True((await h.Service.SetRetentionAsync(h.User, Owner, id, 30)).Ok);
        await h.AddAsync(id, "tile", hours: 1);
        var before = await h.Grain(id).GetAsync();

        Fixture.AdvanceClock(TimeSpan.FromHours(2));
        Assert.Equal(0, await h.Service.SweepIdleAsync(h.User));

        var after = await h.Grain(id).GetAsync();
        Assert.Empty(after.Widgets);
        Assert.Equal(before.LastWriteUtc, after.LastWriteUtc);
        Assert.True(after.Rev > before.Rev);

        // Idle is measured from LastWriteUtc, which the removal left alone. (Not swept here: the idle delete bumps a process-wide counter
        // that CanvasRetentionSweepTests reads while this class may run beside it.)
        Fixture.AdvanceClock(TimeSpan.FromDays(30));
        Assert.True(Cluster.GetSiloServiceProvider(Cluster.Silos[0].SiloAddress).GetRequiredService<TimeProvider>().GetUtcNow() - after.LastWriteUtc > TimeSpan.FromDays(30));
    }

    // AC16: a tick visits only canvases that are due: a deadline a year out is not even read.
    [Fact]
    public async Task Tick_Skips_Canvases_Not_Due()
    {
        var spy = new SpyGrains(new CanvasGrains(Cluster.GrainFactory));
        var h = NewHarness(spy);
        var soon = await h.NewCanvasAsync("soon");
        var far = await h.NewCanvasAsync("far");
        var none = await h.NewCanvasAsync("none");
        await h.AddAsync(soon, "s", hours: 1);
        await h.AddAsync(far, "f", hours: CanvasWidgetExpiryLimits.MaxHours);
        await h.AddAsync(none, "n");
        Fixture.AdvanceClock(TimeSpan.FromHours(2));
        spy.Visited.Clear();

        await h.Service.SweepIdleAsync(h.User);

        Assert.Equal([soon], spy.Visited);
        Assert.Equal(["f"], await h.WidgetTitlesAsync(far));
    }

    // AC17: a too-early row costs a visit that recomputes it; a too-late row is healed by a visit (here the preset forces one).
    [Fact]
    public async Task Stale_Index_Row_Self_Heals()
    {
        var h = NewHarness();
        var early = await h.NewCanvasAsync("early");
        var late = await h.NewCanvasAsync("late");
        var slid = await h.AddAsync(early, "slid", hours: 10);
        var due = await h.AddAsync(late, "due", hours: 1);
        Assert.True((await h.Service.SetRetentionAsync(h.User, Owner, late, 365)).Ok);
        Assert.True(await h.Index.SetNextWidgetExpiryAsync(early, DateTimeOffset.UtcNow.AddDays(-400)));
        Assert.True(await h.Index.SetNextWidgetExpiryAsync(late, DateTimeOffset.UtcNow.AddDays(400)));
        Fixture.AdvanceClock(TimeSpan.FromHours(2));

        await h.Service.SweepIdleAsync(h.User);

        Assert.Equal(["slid"], await h.WidgetTitlesAsync(early));
        Assert.Equal(slid.RemoveAfterUtc, (await h.Index.GetAsync(early))!.NextWidgetExpiryUtc);
        Assert.Empty(await h.WidgetTitlesAsync(late));
        Assert.Equal(default, (await h.Index.GetAsync(late))!.NextWidgetExpiryUtc);
        Assert.NotEqual(default, due.RemoveAfterUtc);
    }

    // AC18: the row only ever moves EARLIER from a write: a slide to a later deadline or a clear leaves it for the next visit.
    [Fact]
    public async Task Index_Row_Only_Moves_Earlier_From_A_Write()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var day = await h.AddAsync(id, "day", hours: 24);
        Assert.Equal(day.RemoveAfterUtc, (await h.Index.GetAsync(id))!.NextWidgetExpiryUtc);

        await h.AddAsync(id, "week", hours: 168);
        Assert.Equal(day.RemoveAfterUtc, (await h.Index.GetAsync(id))!.NextWidgetExpiryUtc);

        var hour = await h.AddAsync(id, "hour", hours: 1);
        Assert.Equal(hour.RemoveAfterUtc, (await h.Index.GetAsync(id))!.NextWidgetExpiryUtc);

        Assert.True((await h.Service.SetWidgetExpiryAsync(h.User, Owner, id, hour.Id, 0)).Ok);
        Assert.Equal(hour.RemoveAfterUtc, (await h.Index.GetAsync(id))!.NextWidgetExpiryUtc);

        Assert.Equal(0, await h.Service.SweepIdleAsync(h.User));
        Fixture.AdvanceClock(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        await h.Service.SweepIdleAsync(h.User);
        Assert.Equal(day.RemoveAfterUtc, (await h.Index.GetAsync(id))!.NextWidgetExpiryUtc);
    }

    // AC19: the reminder follows either trigger: registered by a widget deadline alone, kept while a preset exists, gone when neither does.
    [Fact]
    public async Task Reminder_Follows_Either_Trigger()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        Assert.Empty(await ReminderNamesAsync(h.Index));

        var tile = await h.AddAsync(id, "tile", hours: 1);
        Assert.Equal([CanvasRetentionLimits.SweepReminderName], await ReminderNamesAsync(h.Index));

        Assert.True((await h.Service.SetRetentionAsync(h.User, Owner, id, 30)).Ok);
        Fixture.AdvanceClock(TimeSpan.FromHours(2));
        await h.Service.SweepIdleAsync(h.User);
        Assert.Empty(await h.WidgetTitlesAsync(id));
        Assert.Equal([CanvasRetentionLimits.SweepReminderName], await ReminderNamesAsync(h.Index));

        Assert.True((await h.Service.SetRetentionAsync(h.User, Owner, id, 0)).Ok);
        Assert.Empty(await ReminderNamesAsync(h.Index));

        var again = await h.AddAsync(id, "again", hours: 5);
        Assert.Equal([CanvasRetentionLimits.SweepReminderName], await ReminderNamesAsync(h.Index));
        Assert.True((await h.Service.DeleteCanvasAsync(h.User, Owner, id)).Ok);
        Assert.Empty(await ReminderNamesAsync(h.Index));
        Assert.NotEqual(tile.Id, again.Id);
    }

    // AC20: 15 minutes with only widget deadlines, 6 hours with only a preset, the smaller of the two with both.
    [Fact]
    public async Task Reminder_Period_Rule()
    {
        var h = NewHarness();
        var a = await h.NewCanvasAsync("a");
        var b = await h.NewCanvasAsync("b");

        Assert.True((await h.Service.SetRetentionAsync(h.User, Owner, a, 30)).Ok);
        Assert.Equal((int)CanvasRetentionLimits.MaxSweepPeriod.TotalSeconds, (await ReadStoredAsync<CanvasIndexState>(h.Index, "canvas-index")).SweepPeriodSeconds);

        await h.AddAsync(b, "tile", hours: 3);
        Assert.Equal((int)CanvasRetentionLimits.MinSweepPeriod.TotalSeconds, (await ReadStoredAsync<CanvasIndexState>(h.Index, "canvas-index")).SweepPeriodSeconds);

        Assert.True((await h.Service.SetRetentionAsync(h.User, Owner, a, 0)).Ok);
        Assert.Equal((int)CanvasRetentionLimits.MinSweepPeriod.TotalSeconds, (await ReadStoredAsync<CanvasIndexState>(h.Index, "canvas-index")).SweepPeriodSeconds);

        Assert.True((await h.Service.SetWidgetExpiryAsync(h.User, Owner, b, (await h.Grain(b).GetAsync()).Widgets[0].Id, 0)).Ok);
        Fixture.AdvanceClock(TimeSpan.FromHours(4));
        await h.Service.SweepIdleAsync(h.User);
        Assert.Empty(await ReminderNamesAsync(h.Index));
        Assert.Equal(0, (await ReadStoredAsync<CanvasIndexState>(h.Index, "canvas-index")).SweepPeriodSeconds);
    }

    // The tick itself: a widget deadline alone makes it ask the port to sweep; with neither trigger a stale tick unregisters instead.
    [Fact]
    public async Task Tick_With_A_Widget_Deadline_Asks_The_Port()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        await h.AddAsync(id, "tile", hours: 1);

        await h.Index.AsReference<IRemindable>().ReceiveReminder(CanvasRetentionLimits.SweepReminderName, default);

        Assert.Contains(h.User, Started);
    }

    // Every silo has its own recorder and the index grain may activate on any, so read them all.
    private IReadOnlyList<string> Started
        => [.. Cluster.Silos.SelectMany(s => Cluster.GetSiloServiceProvider(s.SiloAddress).GetRequiredService<RecordingCanvasSweeper>().Started)];

    private async Task<List<string>> ReminderNamesAsync(IGrain grain)
    {
        var table = Cluster.GetSiloServiceProvider(Cluster.Silos[0].SiloAddress).GetRequiredService<IReminderTable>();
        return [.. (await table.ReadRows(grain.GetGrainId())).Reminders.Select(r => r.ReminderName)];
    }

    private static async Task<List<CanvasEvent>> Read(CanvasSubscription live)
    {
        var events = new List<CanvasEvent>();
        await foreach (var item in live.ReadAsync())
        {
            if (item.Event is { } change)
            {
                events.Add(change);
            }
        }

        return events;
    }

    // Records which canvases the service reached for, to prove the sweep does not read a canvas that is not due.
    private sealed class SpyGrains(ICanvasGrains inner) : ICanvasGrains
    {
        public List<string> Visited { get; } = [];

        public ICanvasGrain Canvas(string userId, string canvasId)
        {
            Visited.Add(canvasId);
            return inner.Canvas(userId, canvasId);
        }

        public ICanvasIndexGrain Index(string userId) => inner.Index(userId);

        public ICanvasAgentRegistryGrain Agents(string userId) => inner.Agents(userId);

        public IUserCanvasSharesGrain Shares(string userId) => inner.Shares(userId);

        public ICanvasShareDirectoryGrain ShareDirectory(string tokenHash) => inner.ShareDirectory(tokenHash);
    }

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
        private readonly List<(string Name, long Value)> _measurements = [];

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
            _listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
            {
                lock (_measurements)
                {
                    _measurements.Add((instrument.Name, value));
                }
            });
            _listener.Start();
        }

        public long Sum(string name)
        {
            lock (_measurements)
            {
                return _measurements.Where(m => m.Name == name).Sum(m => m.Value);
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
