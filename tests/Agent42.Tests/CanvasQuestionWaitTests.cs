using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agent42.Tests;

/// <summary>The waiter registry alone (ADR 0168 part 2): caps, wake, cleanup.</summary>
public sealed class CanvasQuestionWaitersTests
{
    [Fact]
    public void TheCaps_ArePerKeyAndPerUser_AndASlotComesBackOnDispose()
    {
        var waiters = new CanvasQuestionWaiters(perKey: 2, perUser: 3);

        var a1 = waiters.TryEnter("u", "k1");
        var a2 = waiters.TryEnter("u", "k1");
        Assert.NotNull(a1);
        Assert.NotNull(a2);
        Assert.Null(waiters.TryEnter("u", "k1"));
        var b1 = waiters.TryEnter("u", "k2");
        Assert.NotNull(b1);
        Assert.Null(waiters.TryEnter("u", "k3"));
        Assert.NotNull(waiters.TryEnter("other-user", "k4"));

        a1!.Dispose();
        a1.Dispose();
        Assert.NotNull(waiters.TryEnter("u", "k1"));
    }

    [Fact]
    public async Task AWake_CompletesEveryRegistrationOfThatWidgetOnly_AndADisposedOneLeavesNothing()
    {
        var waiters = new CanvasQuestionWaiters();
        using var one = waiters.Register("s", "w1");
        using var two = waiters.Register("s", "w1");
        using var other = waiters.Register("s", "w2");
        var gone = waiters.Register("s", "w1");
        gone.Dispose();

        waiters.Wake("s", "w1");

        await one.Woken.WaitAsync(TimeSpan.FromSeconds(2));
        await two.Woken.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(other.Woken.IsCompleted);
        Assert.False(gone.Woken.IsCompleted);
    }
}

/// <summary>
/// <c>canvas_get_answer</c> with a wait (ADR 0168 part 2), on real grains and the real service. The registry is only an accelerator: the
/// tests prove the wake, and that the backstop (shortened here) sees what no wake announced, which is how a second replica is covered.
/// </summary>
public sealed class CanvasQuestionWaitTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private static readonly CanvasAuthor Owner = new("owner", "Owner", CanvasAuthorKind.Owner);

    private const string Choice = """{"prompt":"Deploy?","type":"choice","choices":[{"id":"yes","label":"Yes"},{"id":"no","label":"No"}]}""";

    private sealed record Harness(string User, CanvasService Service, CanvasQuestionWaiters Waiters, InMemoryCanvasBlobs Blobs, IGrainFactory Factory)
    {
        public ICanvasGrain Grain(string canvas) => Factory.GetGrain<ICanvasGrain>(CanvasKeys.GrainKey(User, canvas));

        public async Task<string> NewCanvasAsync() => (await Service.CreateCanvasAsync(User, Owner, "Board")).Data!.Id;

        public async Task<(CanvasAuthor Author, string Id)> NewAgentAsync(string name)
        {
            var saved = await Factory.GetGrain<ICanvasAgentRegistryGrain>(User).MintAsync(new CanvasAgentSpec { Name = name, AllCanvases = true });
            return (new CanvasAuthor(saved.Agent!.Id, name, CanvasAuthorKind.Agent), saved.Agent.Id);
        }

        public async Task<string> AskAsync(string canvas, CanvasAuthor agent)
        {
            var added = await Service.AddWidgetAsync(User, agent, canvas, "question", "Deploy?", Choice);
            Assert.True(added.Ok, added.Message);
            return added.Data!.Widget!.Id;
        }

        public Task<CanvasResult<CanvasChange>> AnswerAsync(string canvas, string widget, string json)
        {
            using var doc = JsonDocument.Parse(json);
            return Service.AnswerQuestionAsync(User, Owner, canvas, widget, 1, doc.RootElement.Clone(), declined: false);
        }
    }

    private Harness NewHarness(TimeSpan? backstop = null, int perKey = 3, int perUser = 10)
    {
        var blobs = new InMemoryCanvasBlobs();
        var waiters = new CanvasQuestionWaiters(backstop ?? TimeSpan.FromMilliseconds(50), perKey, perUser);
        var service = new CanvasService(
            new CanvasGrains(Cluster.GrainFactory), blobs, new CanvasEventHub(), new CanvasWriteLimiter(), NullLogger<CanvasService>.Instance, waiters: waiters);
        return new Harness("cqw-" + Guid.NewGuid().ToString("N"), service, waiters, blobs, Cluster.GrainFactory);
    }

    [Fact]
    public async Task WaitZero_ReturnsOpenAtOnce_AndAnAnswerReturnsWithoutWaiting()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var (agent, _) = await h.NewAgentAsync("Scout");
        var q = await h.AskAsync(canvas, agent);

        var watch = Stopwatch.StartNew();
        var open = await h.Service.WaitForAnswerAsync(h.User, agent, canvas, q, 0);
        Assert.Equal("open", open.Data!.Status);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));

        await h.AnswerAsync(canvas, q, "\"yes\"");
        var answered = await h.Service.WaitForAnswerAsync(h.User, agent, canvas, q, 20);
        Assert.Equal(("answered", 1), (answered.Data!.Status, answered.Data.AnsweredRev));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AWait_ReturnsPromptlyOnTheAnswerEvent_EvenWithAnHourLongBackstop()
    {
        var h = NewHarness(backstop: TimeSpan.FromHours(1));
        var canvas = await h.NewCanvasAsync();
        var (agent, _) = await h.NewAgentAsync("Scout");
        var q = await h.AskAsync(canvas, agent);

        var watch = Stopwatch.StartNew();
        var waiting = h.Service.WaitForAnswerAsync(h.User, agent, canvas, q, 25);
        await Task.Delay(300);
        Assert.False(waiting.IsCompleted);
        await h.AnswerAsync(canvas, q, "\"no\"");
        var result = await waiting.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("answered", result.Data!.Status);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());
        Assert.Equal(0, h.Waiters.Parked);
    }

    [Fact]
    public async Task AnAnswerWrittenWithoutTheEvent_IsSeenByTheBackstop_LikeAnotherReplica()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var (agent, _) = await h.NewAgentAsync("Scout");
        var q = await h.AskAsync(canvas, agent);

        var waiting = h.Service.WaitForAnswerAsync(h.User, agent, canvas, q, 25);
        await Task.Delay(200);
        await h.Grain(canvas).AnswerAsync(q, 1, """{"choice":"yes"}""", declined: false);   // straight to the grain: no Wake

        var result = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("answered", result.Data!.Status);
    }

    [Fact]
    public async Task AWait_EndsOnExpiry_AsExpired()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var (agent, _) = await h.NewAgentAsync("Scout");
        var record = new CanvasWidgetRecord
        {
            Id = "q1",
            Kind = "question",
            Title = "q",
            W = 4,
            H = 4,
            Rev = 1,
            ContentBlobKey = CanvasKeys.BlobKey(h.User, canvas, "q1", 1),
            ContentBytes = Choice.Length,
            ExpiresUtc = DateTimeOffset.UtcNow.AddMilliseconds(600),
        };
        record.SetAuthor(agent);
        await h.Blobs.PutAsync(record.ContentBlobKey, Encoding.UTF8.GetBytes(Choice));
        await h.Grain(canvas).AddWidgetAsync(record);

        var result = await h.Service.WaitForAnswerAsync(h.User, agent, canvas, "q1", 25).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("expired", result.Data!.Status);
    }

    [Fact]
    public async Task AWait_EndsWhenTheWidgetIsRemoved_OrTheCanvasDeleted()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var (agent, _) = await h.NewAgentAsync("Scout");
        var q = await h.AskAsync(canvas, agent);

        var removedWait = h.Service.WaitForAnswerAsync(h.User, agent, canvas, q, 25);
        await Task.Delay(200);
        await h.Service.RemoveWidgetAsync(h.User, Owner, canvas, q);
        Assert.Equal(CanvasOutcome.NotFound, (await removedWait.WaitAsync(TimeSpan.FromSeconds(10))).Status);

        var q2 = await h.AskAsync(canvas, agent);
        var deletedWait = h.Service.WaitForAnswerAsync(h.User, agent, canvas, q2, 25);
        await Task.Delay(200);
        await h.Service.DeleteCanvasAsync(h.User, Owner, canvas);
        Assert.Equal(CanvasOutcome.NotFound, (await deletedWait.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        Assert.Equal(0, h.Waiters.Parked);
    }

    [Fact]
    public async Task AWait_ReAuthorisesOnEveryWake_ARevokedAgentIsRefusedWithinABackstop()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var (agent, agentId) = await h.NewAgentAsync("Scout");
        var q = await h.AskAsync(canvas, agent);

        var waiting = h.Service.WaitForAnswerAsync(h.User, agent, canvas, q, 25);
        await Task.Delay(200);
        await h.Factory.GetGrain<ICanvasAgentRegistryGrain>(h.User).DeleteAsync(agentId);

        var result = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(CanvasOutcome.NotFound, result.Status);
        Assert.Null(result.Data);
    }

    [Fact]
    public async Task ACancelledWait_ReturnsTheLastState_AndFreesItsSlot()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var (agent, _) = await h.NewAgentAsync("Scout");
        var q = await h.AskAsync(canvas, agent);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        var watch = Stopwatch.StartNew();
        var result = await h.Service.WaitForAnswerAsync(h.User, agent, canvas, q, 25, cts.Token);

        Assert.Equal("open", result.Data!.Status);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Equal(0, h.Waiters.Parked);
    }

    [Fact]
    public async Task TheWaiterCaps_RefuseAFourthCallPerKey_AndTheOnesOverTheUserCap()
    {
        var h = NewHarness(perKey: 3, perUser: 4);
        var canvas = await h.NewCanvasAsync();
        var (scout, _) = await h.NewAgentAsync("Scout");
        var (other, _) = await h.NewAgentAsync("Other");
        var q = await h.AskAsync(canvas, scout);
        var q2 = await h.AskAsync(canvas, other);
        using var cts = new CancellationTokenSource();

        var parked = Enumerable.Range(0, 3).Select(_ => h.Service.WaitForAnswerAsync(h.User, scout, canvas, q, 25, cts.Token)).ToList();
        await Task.Delay(300);
        var fourth = await h.Service.WaitForAnswerAsync(h.User, scout, canvas, q, 25, cts.Token);
        var onePerUser = h.Service.WaitForAnswerAsync(h.User, other, canvas, q2, 25, cts.Token);
        await Task.Delay(300);
        var overUser = await h.Service.WaitForAnswerAsync(h.User, other, canvas, q2, 25, cts.Token);

        Assert.Equal(CanvasOutcome.LimitReached, fourth.Status);
        Assert.Equal(CanvasOutcome.LimitReached, overUser.Status);
        Assert.Equal(4, h.Waiters.Parked);
        await cts.CancelAsync();
        await Task.WhenAll(parked.Append(onePerUser));
        Assert.Equal(0, h.Waiters.Parked);
    }

    [Fact]
    public async Task OnlyTheAuthorWaits_AnotherAgentIsRefusedAsAnUnknownWidget_AndNothingIsParked()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var (scout, _) = await h.NewAgentAsync("Scout");
        var (other, _) = await h.NewAgentAsync("Other");
        var q = await h.AskAsync(canvas, scout);

        var result = await h.Service.WaitForAnswerAsync(h.User, other, canvas, q, 25);

        Assert.Equal(CanvasOutcome.NotFound, result.Status);
        Assert.Equal(0, h.Waiters.Parked);
    }
}
