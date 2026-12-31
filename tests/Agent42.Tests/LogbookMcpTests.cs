using System.Net;
using System.Text;
using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;

namespace Agent42.Tests;

/// <summary><c>log_work</c> on the canvas MCP surface (ADR 0185): any canvas key may log, and change only what it logged itself.</summary>
public sealed class LogbookMcpTests(CanvasMcpFixture fixture) : SharedClusterTests<CanvasMcpFixture>(fixture)
{
    private async Task<(string User, string Key, CanvasAgent Agent)> SeedAsync(string? user = null, string name = "Claude")
    {
        user ??= $"logmcp-{Guid.NewGuid():N}";
        // No canvas access at all: logging does not need any.
        var minted = await Cluster.GrainFactory.GetGrain<ICanvasAgentRegistryGrain>(user).MintAsync(new CanvasAgentSpec { Name = name });
        return (user, minted.RawKey!, minted.Agent!);
    }

    private async Task<(string Text, bool IsError)> CallAsync(string key, object arguments, string tool = "log_work")
    {
        var body = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments } });
        using var request = new HttpRequestMessage(HttpMethod.Post, CanvasMcpLimits.RoutePrefix) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        request.Headers.Add("X-Api-Key", key);
        using var response = await Fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        var result = JsonDocument.Parse(text[(text.IndexOf("data:", StringComparison.Ordinal) + 5)..]).RootElement.GetProperty("result");
        return (result.GetProperty("content")[0].GetProperty("text").GetString()!, result.TryGetProperty("isError", out var error) && error.GetBoolean());
    }

    private async Task<string> LogAsync(string key, object arguments)
    {
        var (text, isError) = await CallAsync(key, arguments);
        Assert.False(isError, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("entryId").GetString()!;
    }

    private async Task<IReadOnlyList<LogbookEntry>> EntriesAsync(string user)
        => (await LogbookReader.ReadAsync(Cluster.GrainFactory, user, new LogbookQuery(null, null, null, null, null, null, 0), null, 100)).Entries;

    [Fact]
    public async Task AnEntry_IsTheKeysOwn_AndHoldsWhatWasSent()
    {
        var (user, key, agent) = await SeedAsync();

        var (text, isError) = await CallAsync(key, new
        {
            title = "Fix the importer",
            outcome = "partial",
            summary = "Two tests **still** fail.",
            project = "agent42",
            actor = "reviewer",
            startedMinutesAgo = 30,
            links = new object[] { new { url = "https://example.com/pr/1", label = "PR" }, new { url = "/canvas/?c=1" } },
        });

        Assert.False(isError, text);
        var entry = Assert.Single(await EntriesAsync(user));
        Assert.Equal(
            (LogbookKinds.Agent, agent.Id, "Claude", "reviewer", "Fix the importer", "Two tests **still** fail.", LogbookOutcomes.Partial, "agent42"),
            (entry.Kind, entry.AuthorId, entry.Author, entry.Actor, entry.Title, entry.Summary, entry.Outcome, entry.Project));
        Assert.Equal([new LogbookLink("PR", "https://example.com/pr/1"), new LogbookLink("", "/canvas/?c=1")], entry.Links);
        Assert.Equal(30, (entry.FinishedAt - entry.StartedAt).TotalMinutes, 0);
        Assert.EndsWith($"/office/?view=logbook&log={entry.Id}", JsonDocument.Parse(text).RootElement.GetProperty("url").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEntryId_ReplacesTheKeysOwnEntry_AndKeepsItsStart()
    {
        var (user, key, _) = await SeedAsync();
        var id = await LogAsync(key, new { title = "Draft", outcome = "partial", summary = "Half.", startedMinutesAgo = 60 });
        var before = Assert.Single(await EntriesAsync(user));

        Assert.Equal(id, await LogAsync(key, new { title = "Final", outcome = "done", summary = "All.", entryId = id }));

        var entry = Assert.Single(await EntriesAsync(user));
        Assert.Equal(("Final", LogbookOutcomes.Done, before.StartedAt, 1), (entry.Title, entry.Outcome, entry.StartedAt, entry.Runs));
    }

    [Fact]
    public async Task ACorrectionFromALaterMonth_KeepsTheEntrysPlace()
    {
        var (user, key, agent) = await SeedAsync();
        var writer = new LogbookWriter(Cluster.GrainFactory, Microsoft.Extensions.Logging.Abstractions.NullLogger<LogbookWriter>.Instance);
        var id = await writer.WriteAsync(user, new LogbookWork(LogbookKinds.Agent, "old", agent.Id, "Claude", "Draft", "Half.", LogbookOutcomes.Partial)
        {
            FinishedAt = DateTimeOffset.UtcNow.AddDays(-40),
        });
        var before = Assert.Single(await EntriesAsync(user));

        Assert.Equal(id, await LogAsync(key, new { title = "Final", outcome = "done", summary = "All.", entryId = id }));

        var entry = Assert.Single(await EntriesAsync(user));
        Assert.Equal(("Final", before.FinishedAt), (entry.Title, entry.FinishedAt));
    }

    // Another key of the same user, another user's key, an automatic entry and nonsense all read the same.
    [Fact]
    public async Task AnyOtherEntryId_IsNotFound()
    {
        var mine = await SeedAsync();
        var id = await LogAsync(mine.Key, new { title = "Mine", outcome = "done", summary = "x" });
        var sibling = await SeedAsync(mine.User, "Sibling");
        var stranger = await SeedAsync();
        var writer = new LogbookWriter(Cluster.GrainFactory, Microsoft.Extensions.Logging.Abstractions.NullLogger<LogbookWriter>.Instance);
        var automatic = await writer.WriteAsync(mine.User, new LogbookWork(LogbookKinds.Session, "s", mine.Agent.Id, "Claude", "Session", null, LogbookOutcomes.Unreported));

        foreach (var (key, target) in new[] { (sibling.Key, id), (stranger.Key, id), (mine.Key, automatic!), (mine.Key, "nope"), (mine.Key, "202612-" + new string('0', 32)) })
        {
            Assert.Equal(("Entry not found.", true), await CallAsync(key, new { title = "Taken over", outcome = "done", summary = "x", entryId = target }));
        }

        Assert.DoesNotContain(await EntriesAsync(mine.User), e => e.Title == "Taken over");
        Assert.Empty(await EntriesAsync(stranger.User));
    }

    public static TheoryData<string, object> Refused() => new()
    {
        { "title is required", new { title = " ", outcome = "done", summary = "x" } },
        { "title must be one line", new { title = "a\nb", outcome = "done", summary = "x" } },
        { "at most 120", new { title = new string('a', 121), outcome = "done", summary = "x" } },
        { "outcome must be", new { title = "t", outcome = "unreported", summary = "x" } },
        { "at most 2000", new { title = "t", outcome = "done", summary = new string('a', 2001) } },
        { "at most 60", new { title = "t", outcome = "done", summary = "x", project = new string('a', 61) } },
        { "startedMinutesAgo is", new { title = "t", outcome = "done", summary = "x", startedMinutesAgo = -1 } },
        { "Every link needs", new { title = "t", outcome = "done", summary = "x", links = new[] { new { url = "javascript:alert(1)" } } } },
        { "Every link needs", new { title = "t", outcome = "done", summary = "x", links = new[] { new { url = "//evil.example" } } } },
        { "At most 8 links", new { title = "t", outcome = "done", summary = "x", links = Enumerable.Repeat(new { url = "/" }, 9).ToArray() } },
        { "label is at most 80", new { title = "t", outcome = "done", summary = "x", links = new[] { new { url = "/", label = new string('a', 81) } } } },
        { "24", new { title = "t", outcome = "done", summary = "x", actor = new string('a', 25) } },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task ABadReport_IsRefused_AndNothingIsStored(string reason, object arguments)
    {
        var (user, key, _) = await SeedAsync();

        var (text, isError) = await CallAsync(key, arguments);

        Assert.True(isError);
        Assert.Contains(reason, text, StringComparison.Ordinal);
        Assert.Empty(await EntriesAsync(user));
    }

    [Fact]
    public async Task TheLimit_IsPerKey_AndLeavesTheCanvasAlone()
    {
        var (user, key, _) = await SeedAsync();
        for (var i = 0; i < LogbookWriteLimiter.PerMinute; i++)
        {
            await LogAsync(key, new { title = "t" + i, outcome = "done", summary = "x" });
        }

        var (text, isError) = await CallAsync(key, new { title = "one more", outcome = "done", summary = "x" });
        Assert.True(isError);
        Assert.Contains("Too many entries", text, StringComparison.Ordinal);
        Assert.False((await CallAsync(key, new { }, "canvas_list")).IsError);
        await LogAsync((await SeedAsync(user, "Other")).Key, new { title = "t", outcome = "done", summary = "x" });
    }
}
