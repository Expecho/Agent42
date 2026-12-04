using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>AC 3, 4 (poller half) and the failure / budget behaviour of the pure poller (ADR 0162).</summary>
public class MailWatchPollerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private static MailWatch Watch(MailWatchKind kind, params string[] seen) => new()
    {
        Name = "w",
        Kind = kind,
        ServerId = "s",
        ThreadId = kind == MailWatchKind.Thread ? "t1" : null,
        Query = kind == MailWatchKind.Query ? "from:bob" : null,
        Goal = "reply politely",
        CreatedUtc = Now.AddDays(-1),
        ExpiresUtc = Now.AddDays(6),
        NextCheckUtc = Now,
        SeenMessageIds = [.. seen],
    };

    private static string Thread(params string[] ids)
        => JsonSerializer.Serialize(new { thread = new { id = "t1", subject = "s", messages = ids.Select(i => new { id = i, from = "f", date = "d", body = "b" }) } });

    private static string Email(string id, params string[] labels)
        => JsonSerializer.Serialize(new { message = new { id, threadId = "t1", from = "bob@x", subject = "Re", date = "d", body = "body " + id, labels } });

    private static string Search(params string[] ids)
        => JsonSerializer.Serialize(new { messages = ids.Select(i => new { id = i, threadId = "t", from = "bob@x", subject = "S", snippet = "snip " + i, date = "d" }) });

    private sealed class FakeGmail(Func<string, IReadOnlyDictionary<string, object?>, object?> reply)
    {
        public List<(string Tool, IReadOnlyDictionary<string, object?> Args)> Calls { get; } = [];

        public Task<object?> Invoke(string tool, IReadOnlyDictionary<string, object?> args, CancellationToken ct)
        {
            Calls.Add((tool, args));
            return Task.FromResult(reply(tool, args));
        }
    }

    [Fact]
    public async Task Thread_NewMessageFromSomeoneElse_IsNews()
    {
        var gmail = new FakeGmail((tool, args) => tool == "read_thread" ? Thread("m1", "m2") : Email((string)args["messageId"]!, "INBOX"));

        var outcome = await MailWatchPoller.PollAsync(Watch(MailWatchKind.Thread, "m1"), gmail.Invoke, Now, CancellationToken.None);

        Assert.Equal("m2", Assert.Single(outcome.News).MessageId);
        Assert.Contains("m2", outcome.Watch.SeenMessageIds);
        Assert.Equal(Now.AddMinutes(240), outcome.Watch.NextCheckUtc);
        Assert.Equal(["read_thread", "read_email"], gmail.Calls.Select(c => c.Tool));
    }

    [Theory]
    [InlineData("SENT")]
    [InlineData("DRAFT")]
    public async Task Thread_SentAndDraftLabels_AreNotNews(string label)
    {
        var gmail = new FakeGmail((tool, args) => tool == "read_thread" ? Thread("m1", "m2") : Email((string)args["messageId"]!, label));

        var outcome = await MailWatchPoller.PollAsync(Watch(MailWatchKind.Thread, "m1"), gmail.Invoke, Now, CancellationToken.None);

        Assert.Empty(outcome.News);
        Assert.Contains("m2", outcome.Watch.SeenMessageIds); // consumed, so it never reappears
    }

    [Fact]
    public async Task Thread_NothingNew_MakesNoReadEmailCall()
    {
        var gmail = new FakeGmail((_, _) => Thread("m1"));

        var outcome = await MailWatchPoller.PollAsync(Watch(MailWatchKind.Thread, "m1"), gmail.Invoke, Now, CancellationToken.None);

        Assert.Empty(outcome.News);
        Assert.Single(gmail.Calls);
    }

    [Fact]
    public async Task Thread_ReadEmailCallsAreCappedAndTheRestWaits()
    {
        var ids = Enumerable.Range(1, 14).Select(i => $"m{i}").ToArray();
        var gmail = new FakeGmail((tool, args) => tool == "read_thread" ? Thread(ids) : Email((string)args["messageId"]!));

        var outcome = await MailWatchPoller.PollAsync(Watch(MailWatchKind.Thread), gmail.Invoke, Now, CancellationToken.None);

        Assert.Equal(MailWatchLimits.MaxReadEmailCallsPerTick, outcome.News.Count);
        Assert.DoesNotContain("m14", outcome.Watch.SeenMessageIds);
    }

    [Fact]
    public async Task Query_OnlyUnseenIdsAreNews_AndTheQueryIsNarrowed()
    {
        var gmail = new FakeGmail((_, _) => Search("old", "new"));
        var watch = Watch(MailWatchKind.Query, "old");

        var outcome = await MailWatchPoller.PollAsync(watch, gmail.Invoke, Now, CancellationToken.None);

        Assert.Equal("new", Assert.Single(outcome.News).MessageId);
        var args = Assert.Single(gmail.Calls).Args;
        var query = (string)args["query"]!;
        Assert.Equal($"from:bob after:{watch.CreatedUtc.ToUnixTimeSeconds()} -in:sent -in:drafts", query);
        Assert.Equal(10, args["maxResults"]);
        Assert.False(outcome.MayBeMore);
    }

    [Fact]
    public async Task Query_AFullPageOfNewHits_MayBeMore()
    {
        var gmail = new FakeGmail((_, _) => Search([.. Enumerable.Range(1, 10).Select(i => $"n{i}")]));

        var outcome = await MailWatchPoller.PollAsync(Watch(MailWatchKind.Query), gmail.Invoke, Now, CancellationToken.None);

        Assert.True(outcome.MayBeMore);
        Assert.Equal(10, outcome.News.Count);
    }

    [Fact]
    public async Task SeenIds_AreCappedKeepingTheNewest()
    {
        var seen = Enumerable.Range(1, MailWatchLimits.SeenIdsCap).Select(i => $"s{i}").ToArray();
        var gmail = new FakeGmail((_, _) => Search("fresh"));

        var outcome = await MailWatchPoller.PollAsync(Watch(MailWatchKind.Query, seen), gmail.Invoke, Now, CancellationToken.None);

        Assert.Equal(MailWatchLimits.SeenIdsCap, outcome.Watch.SeenMessageIds.Count);
        Assert.Equal("fresh", outcome.Watch.SeenMessageIds[^1]);
        Assert.DoesNotContain("s1", outcome.Watch.SeenMessageIds);
    }

    [Fact]
    public async Task Failure_AdvancesTheScheduleAndNotifiesOnceAtTheThreshold()
    {
        var gmail = new FakeGmail((_, _) => """{"notice":"Gmail is unhappy."}""");
        var watch = Watch(MailWatchKind.Query);

        var first = await MailWatchPoller.PollAsync(watch, gmail.Invoke, Now, CancellationToken.None);
        var second = await MailWatchPoller.PollAsync(first.Watch, gmail.Invoke, Now, CancellationToken.None);
        var third = await MailWatchPoller.PollAsync(second.Watch, gmail.Invoke, Now, CancellationToken.None);

        Assert.False(first.NotifyFailure);
        Assert.Equal(1, first.Watch.ConsecutiveFailures);
        Assert.Equal(Now.AddMinutes(240), first.Watch.NextCheckUtc);
        Assert.True(second.NotifyFailure);
        Assert.True(second.Watch.FailureNotified);
        Assert.False(third.NotifyFailure);
        Assert.Equal("Gmail is unhappy.", third.Failure);
    }

    [Fact]
    public async Task Success_ResetsFailures()
    {
        var gmail = new FakeGmail((_, _) => Search());
        var failing = Watch(MailWatchKind.Query) with { ConsecutiveFailures = 3, FailureNotified = true };

        var outcome = await MailWatchPoller.PollAsync(failing, gmail.Invoke, Now, CancellationToken.None);

        Assert.Equal(0, outcome.Watch.ConsecutiveFailures);
        Assert.False(outcome.Watch.FailureNotified);
    }

    [Fact]
    public async Task ThrownException_IsAFailure()
    {
        McpToolInvoker boom = (_, _, _) => throw new InvalidOperationException("server gone");

        var outcome = await MailWatchPoller.PollAsync(Watch(MailWatchKind.Query), boom, Now, CancellationToken.None);

        Assert.Equal("server gone", outcome.Failure);
        Assert.Equal(1, outcome.Watch.ConsecutiveFailures);
    }

    [Fact]
    public async Task BudgetExceeded_LeavesTheWatchUnchanged()
    {
        using var cts = new CancellationTokenSource();
        McpToolInvoker slow = (_, _, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<object?>(null);
        };
        var watch = Watch(MailWatchKind.Query, "a");

        var outcome = await MailWatchPoller.PollAsync(watch, slow, Now, cts.Token);

        Assert.True(outcome.Cut);
        Assert.Same(watch, outcome.Watch);
    }

    [Fact]
    public async Task Baseline_ReturnsEveryIdOrTheFailure()
    {
        var ok = new FakeGmail((_, _) => Thread("m1", "m2"));
        var bad = new FakeGmail((_, _) => """{"notice":"nope"}""");

        var good = await MailWatchPoller.BaselineAsync(MailWatchKind.Thread, "t1", null, Now, ok.Invoke, CancellationToken.None);
        var failed = await MailWatchPoller.BaselineAsync(MailWatchKind.Query, null, "q", Now, bad.Invoke, CancellationToken.None);

        Assert.Equal(["m1", "m2"], good.Value);
        Assert.Equal("nope", failed.Failure);
    }
}
