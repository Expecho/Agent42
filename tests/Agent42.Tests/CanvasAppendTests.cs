using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agent42.Tests;

/// <summary>
/// Appending to a log widget (ADR 0166 amendment, log append): the rolling window, the lock, the stale-revision retry, the budgets and the
/// ownership rule, on real grains and the real service. The concurrency test proves the IN-PROCESS lock only: across the two replicas of a
/// rollover the grain's <c>ExpectedRev</c> check is the backstop, which the retry test exercises.
/// </summary>
public sealed class CanvasAppendTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private static readonly CanvasAuthor Owner = new("owner", "Owner", CanvasAuthorKind.Owner);

    private sealed record Harness(string User, CanvasService Service, InMemoryCanvasBlobs Blobs, IGrainFactory Factory)
    {
        public ICanvasGrain Grain(string canvas) => Factory.GetGrain<ICanvasGrain>(CanvasKeys.GrainKey(User, canvas));

        public async Task<string> NewCanvasAsync() => (await Service.CreateCanvasAsync(User, Owner, "Board")).Data!.Id;

        public async Task<string> AddAsync(string canvas, string content, CanvasAuthor? author = null, string kind = "log")
        {
            var added = await Service.AddWidgetAsync(User, author ?? Owner, canvas, kind, "w", content);
            Assert.True(added.Ok, added.Message);
            return added.Data!.Widget!.Id;
        }

        public async Task<string> ContentAsync(string canvas, string widget)
            => (await Service.ReadWidgetContentAsync(User, Owner, canvas, widget)).Data!.Content;

        public async Task<CanvasAuthor> NewAgentAsync(string name)
        {
            var saved = await Factory.GetGrain<ICanvasAgentRegistryGrain>(User).MintAsync(new CanvasAgentSpec { Name = name, AllCanvases = true });
            return new CanvasAuthor(saved.Agent!.Id, name, CanvasAuthorKind.Agent);
        }
    }

    private Harness NewHarness(
        int writesPerMinute = CanvasLimits.MaxWritesPerMinutePerKey, int budgetPerHour = CanvasLimits.MaxWritesPerHourPerUser,
        int appendsPerHour = CanvasLimits.MaxAppendsPerHourPerUser, long? userByteCap = null, ICanvasBlobs? store = null)
    {
        var blobs = new InMemoryCanvasBlobs();
        var service = new CanvasService(
            new CanvasGrains(Cluster.GrainFactory), store ?? blobs, new CanvasEventHub(), new CanvasWriteLimiter(limit: writesPerMinute),
            NullLogger<CanvasService>.Instance, new CanvasUserWriteBudget(limit: budgetPerHour), userByteCap,
            appendBudget: new CanvasAppendBudget(limit: appendsPerHour));
        return new Harness("ca-" + Guid.NewGuid().ToString("N"), service, blobs, Cluster.GrainFactory);
    }

    private static string Lines(int from, int to) => string.Join('\n', Enumerable.Range(from, to - from).Select(i => "line " + i));

    [Fact]
    public async Task Append_ToAnEmptyishLog_AddsAtTheEnd_AndLeavesOneBlob()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var widget = await h.AddAsync(canvas, "start");

        var first = await h.Service.AppendWidgetAsync(h.User, Owner, canvas, widget, "two\r\nthree");
        var second = await h.Service.AppendWidgetAsync(h.User, Owner, canvas, widget, "four\n");

        Assert.True(first.Ok, first.Message);
        Assert.True(second.Ok, second.Message);
        Assert.Equal(3, second.Data!.Widget!.Rev);
        Assert.Equal("start\ntwo\nthree\nfour", await h.ContentAsync(canvas, widget));
        var record = (await h.Grain(canvas).GetAsync()).Widgets.Single();
        Assert.Empty(record.Revisions);
        Assert.Equal([record.ContentBlobKey], h.Blobs.Keys);
    }

    [Fact]
    public async Task Append_ToAFullLog_RollsTheOldestLinesOff_NeverTheNewOnes()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var widget = await h.AddAsync(canvas, Lines(0, CanvasLimits.MaxLogLines));

        var result = await h.Service.AppendWidgetAsync(h.User, Owner, canvas, widget, Lines(1000, 1003));

        Assert.True(result.Ok, result.Message);
        var lines = CanvasLogText.Lines(await h.ContentAsync(canvas, widget));
        Assert.Equal(CanvasLimits.MaxLogLines, lines.Length);
        Assert.Equal(["line 3", "line 4"], lines[..2]);
        Assert.Equal(["line 1000", "line 1001", "line 1002"], lines[^3..]);
    }

    [Fact]
    public async Task Append_RollsByBytesToo_OnLineBoundaries()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        // 300 lines of 105 characters: 31.8 KB, under both caps; a 5 KB append pushes it over the byte cap long before the line cap.
        string Wide(char c, int n) => string.Join('\n', Enumerable.Range(0, n).Select(i => new string(c, 100) + i.ToString("D5")));
        var widget = await h.AddAsync(canvas, Wide('a', 300));
        var added = Wide('z', 45);

        var result = await h.Service.AppendWidgetAsync(h.User, Owner, canvas, widget, added);

        Assert.True(result.Ok, result.Message);
        var content = await h.ContentAsync(canvas, widget);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(content) <= CanvasLimits.MaxLogBytes);
        Assert.EndsWith(added, content, StringComparison.Ordinal);
        Assert.All(CanvasLogText.Lines(content), l => Assert.Equal(105, l.Length));
        Assert.True(CanvasLogText.Lines(content).Length < 345);
    }

    [Fact]
    public async Task TwoConcurrentAppenders_LoseNoLines_AndPublishInRevOrder()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var widget = await h.AddAsync(canvas, "start");

        var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => h.Service.AppendWidgetAsync(h.User, Owner, canvas, widget, "a" + i)));

        Assert.All(results, r => Assert.True(r.Ok, r.Message));
        // Serialised under the lock: every append got its own revision (2 to 41, no gap, no duplicate), and none lost a line.
        Assert.Equal(Enumerable.Range(2, 40), results.Select(r => r.Data!.Widget!.Rev).Order());
        var lines = CanvasLogText.Lines(await h.ContentAsync(canvas, widget));
        Assert.Equal(41, lines.Length);
        Assert.Equal(40, lines.Skip(1).Distinct().Count());
        Assert.Single(h.Blobs.Keys);
    }

    [Fact]
    public async Task AStaleRevision_RetriesOnce_AndTheContentIsNotLost()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var widget = await h.AddAsync(canvas, "start");
        // Another replica commits between this call's read and its write: simulate it from inside the blob read.
        var racing = new RacingBlobs(h.Blobs);
        var service = new CanvasService(
            new CanvasGrains(Cluster.GrainFactory), racing, new CanvasEventHub(), new CanvasWriteLimiter(), NullLogger<CanvasService>.Instance);
        racing.OnFirstRead = async () => await h.Service.UpdateWidgetAsync(h.User, Owner, canvas, widget, null, "start\nrival");

        var result = await service.AppendWidgetAsync(h.User, Owner, canvas, widget, "mine");

        Assert.True(result.Ok, result.Message);
        Assert.Equal("start\nrival\nmine", await h.ContentAsync(canvas, widget));
    }

    private sealed class RacingBlobs(InMemoryCanvasBlobs inner) : ICanvasBlobs
    {
        public Func<Task>? OnFirstRead { get; set; }

        public async Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default)
        {
            var bytes = await inner.GetAsync(key, cancellationToken);
            if (OnFirstRead is { } race)
            {
                OnFirstRead = null;
                await race();
            }

            return bytes;
        }

        public Task PutAsync(string key, byte[] content, CancellationToken cancellationToken = default) => inner.PutAsync(key, content, cancellationToken);

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) => inner.DeleteAsync(key, cancellationToken);

        public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default) => inner.DeleteByPrefixAsync(prefix, cancellationToken);
    }

    [Fact]
    public async Task AnOversizeAppend_IsRefused_AndChangesNothing()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var widget = await h.AddAsync(canvas, "keep");
        var tooManyLines = Lines(0, CanvasLimits.MaxLogAppendLines + 1);
        var tooManyBytes = string.Join('\n', Enumerable.Repeat(new string('x', 400), 21));
        var longLine = new string('x', CanvasLimits.MaxLogLineChars + 1);

        foreach (var text in new[] { tooManyLines, tooManyBytes, longLine, "", "  \n " })
        {
            var refused = await h.Service.AppendWidgetAsync(h.User, Owner, canvas, widget, text);
            Assert.Equal(CanvasOutcome.Invalid, refused.Status);
        }

        Assert.Equal("keep", await h.ContentAsync(canvas, widget));
        Assert.Equal(1, (await h.Grain(canvas).GetAsync()).Widgets.Single().Rev);
        Assert.Single(h.Blobs.Keys);
    }

    [Fact]
    public async Task AppendToANonLog_IsRefused()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var widget = await h.AddAsync(canvas, "# note", kind: "markdown");

        var refused = await h.Service.AppendWidgetAsync(h.User, Owner, canvas, widget, "x");

        Assert.Equal(CanvasOutcome.Invalid, refused.Status);
        Assert.Contains("only on log widgets", refused.Message, StringComparison.Ordinal);
        Assert.Equal("# note", await h.ContentAsync(canvas, widget));
    }

    [Fact]
    public async Task AnAgent_AppendsToItsOwnLogOnly_AndAnUnknownCanvasIsUniform()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var scout = await h.NewAgentAsync("Scout");
        var rival = await h.NewAgentAsync("Rival");
        var mine = await h.AddAsync(canvas, "start", scout);
        var owners = await h.AddAsync(canvas, "owner", Owner);

        var own = await h.Service.AppendWidgetAsync(h.User, scout, canvas, mine, "ok");
        var byRival = await h.Service.AppendWidgetAsync(h.User, rival, canvas, mine, "no");
        var ofOwner = await h.Service.AppendWidgetAsync(h.User, scout, canvas, owners, "no");
        var unknown = await h.Service.AppendWidgetAsync(h.User, scout, "nope", mine, "no");
        var theOwner = await h.Service.AppendWidgetAsync(h.User, Owner, canvas, mine, "owner appends too");

        Assert.True(own.Ok, own.Message);
        Assert.Equal(CanvasOutcome.Forbidden, byRival.Status);
        Assert.Equal(CanvasOutcome.Forbidden, ofOwner.Status);
        Assert.Equal(CanvasOutcome.NotFound, unknown.Status);
        Assert.True(theOwner.Ok, theOwner.Message);
        Assert.Equal("start\nok\nowner appends too", await h.ContentAsync(canvas, mine));
    }

    [Fact]
    public async Task Appends_BypassTheHourlyWriteBudget_UseTheirOwn_AndTheKeyLimitStillApplies()
    {
        // A write budget of 2 would refuse the third WRITE; appends do not touch it. The append budget of 5 refuses the sixth append.
        var h = NewHarness(budgetPerHour: 2, appendsPerHour: 5);
        var canvas = await h.NewCanvasAsync();
        var scout = await h.NewAgentAsync("Scout");
        var widget = (await h.Service.AddWidgetAsync(h.User, scout, canvas, "log", "w", "start")).Data!.Widget!.Id;

        for (var i = 0; i < 5; i++)
        {
            var ok = await h.Service.AppendWidgetAsync(h.User, scout, canvas, widget, "l" + i);
            Assert.True(ok.Ok, $"append {i}: {ok.Message}");
        }

        var sixth = await h.Service.AppendWidgetAsync(h.User, scout, canvas, widget, "l5");
        Assert.Equal(CanvasOutcome.RateLimited, sixth.Status);
        // The owner is exempt from both.
        Assert.True((await h.Service.AppendWidgetAsync(h.User, Owner, canvas, widget, "owner")).Ok);

        // The per-key minute limit counts appends too.
        var k = NewHarness(writesPerMinute: 3);
        var canvas2 = await k.NewCanvasAsync();
        var bot = await k.NewAgentAsync("Bot");
        var log = (await k.Service.AddWidgetAsync(k.User, bot, canvas2, "log", "w", "start")).Data!.Widget!.Id;
        Assert.True((await k.Service.AppendWidgetAsync(k.User, bot, canvas2, log, "a")).Ok);
        Assert.True((await k.Service.AppendWidgetAsync(k.User, bot, canvas2, log, "b")).Ok);
        Assert.Equal(CanvasOutcome.RateLimited, (await k.Service.AppendWidgetAsync(k.User, bot, canvas2, log, "c")).Status);
    }

    [Fact]
    public async Task Append_OverTheUserByteCap_IsRefused_AndANetShrinkIsNot()
    {
        var h = NewHarness(userByteCap: 1000);
        var canvas = await h.NewCanvasAsync();
        var widget = await h.AddAsync(canvas, new string('x', 450));
        await h.AddAsync(canvas, new string('y', 500), kind: "text");

        var refused = await h.Service.AppendWidgetAsync(h.User, Owner, canvas, widget, new string('z', 100));

        Assert.Equal(CanvasOutcome.LimitReached, refused.Status);
        Assert.Equal(450, (await h.ContentAsync(canvas, widget)).Length);
        Assert.Single(h.Blobs.Keys, k => k.Contains(widget, StringComparison.Ordinal));
    }
}
