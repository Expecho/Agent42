using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text;
using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>The entry a client session leaves when nobody logged it (ADR 0185), driven through the presence route.</summary>
public sealed class LogbookSessionTests(CanvasMcpFixture fixture) : SharedClusterTests<CanvasMcpFixture>(fixture)
{
    private sealed record Client(string User, string Key, string Session);

    private async Task<Client> NewAsync()
    {
        var user = $"logses-{Guid.NewGuid():N}";
        var minted = await Cluster.GrainFactory.GetGrain<ICanvasAgentRegistryGrain>(user).MintAsync(new CanvasAgentSpec { Name = "Claude" });
        return new Client(user, minted.RawKey!, "beef" + Guid.NewGuid().ToString("N"));
    }

    private async Task ReportAsync(Client client, string presenceEvent, string? tool = null, string? repo = "agent42", int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            var body = JsonSerializer.Serialize(new { @event = presenceEvent, session = client.Session, tool, repo, client = "claude-code", at = 1 });
            using var request = new HttpRequestMessage(HttpMethod.Post, OfficePresenceEndpoint.Route) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Add("X-Api-Key", client.Key);
            using var response = await Fixture.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }
    }

    private async Task<IReadOnlyList<LogbookEntry>> EntriesAsync(Client client)
        => (await LogbookReader.ReadAsync(Cluster.GrainFactory, client.User, new LogbookQuery(null, null, null, null, null, null, 0), null, 100)).Entries;

    private const string LogWork = "mcp__agent42-canvas__log_work";

    [Fact]
    public async Task ABusySession_LeavesOneBareEntry_EvenWhenItsEndComesTwice()
    {
        var client = await NewAsync();
        await ReportAsync(client, "session_start");
        await ReportAsync(client, "tool_end", "Bash", times: LogbookSessionGrain.ToolCallsThatCount);
        await ReportAsync(client, "session_end");
        var first = Assert.Single(await EntriesAsync(client));
        Fixture.AdvanceClock(TimeSpan.FromMinutes(1));
        await ReportAsync(client, "session_end");

        var entry = Assert.Single(await EntriesAsync(client));
        Assert.Equal(first.FinishedAt, entry.FinishedAt);
        Assert.Equal(
            (LogbookKinds.Session, "Claude", "Session in agent42", "", LogbookOutcomes.Unreported, "agent42"),
            (entry.Kind, entry.Author, entry.Title, entry.Summary, entry.Outcome, entry.Project));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public async Task ALongSession_CountsWhenItDidSomething(int toolCalls, bool logged)
    {
        var client = await NewAsync();
        await ReportAsync(client, "session_start");
        await ReportAsync(client, "tool_end", "Bash", times: toolCalls);
        Fixture.AdvanceClock(LogbookSessionGrain.TimeThatCounts);
        await ReportAsync(client, "session_end");

        Assert.Equal(logged ? 1 : 0, (await EntriesAsync(client)).Count);
    }

    [Fact]
    public async Task AShortSession_AndOneWhoseStartWasMissed_LeaveNothing()
    {
        var brief = await NewAsync();
        await ReportAsync(brief, "session_start");
        await ReportAsync(brief, "tool_end", "Bash", times: LogbookSessionGrain.ToolCallsThatCount - 1);
        await ReportAsync(brief, "session_end");
        var missed = await NewAsync();
        await ReportAsync(missed, "tool_end", "Bash", times: LogbookSessionGrain.ToolCallsThatCount);
        await ReportAsync(missed, "session_end");

        Assert.Empty(await EntriesAsync(brief));
        Assert.Empty(await EntriesAsync(missed));
    }

    // The hooks are asynchronous: the report of log_work can come before or after the end.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALoggedSession_LeavesNoBareEntry(bool inTime)
    {
        var client = await NewAsync();
        await ReportAsync(client, "session_start");
        await ReportAsync(client, "tool_end", "Bash", times: LogbookSessionGrain.ToolCallsThatCount);
        await ReportAsync(client, inTime ? "tool_end" : "session_end", inTime ? LogWork : null);
        Assert.Equal(inTime ? 0 : 1, (await EntriesAsync(client)).Count);
        await ReportAsync(client, inTime ? "session_end" : "tool_end", inTime ? null : LogWork);

        Assert.Empty(await EntriesAsync(client));
    }

    // Logging one stretch says nothing about the other, whichever comes first.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(null)]
    public async Task AResumedSession_IsNewWork(int? loggedStretch)
    {
        var client = await NewAsync();
        for (var stretch = 0; stretch < 2; stretch++)
        {
            await ReportAsync(client, "session_start");
            await ReportAsync(client, "tool_end", "Bash", $"stretch-{stretch}", LogbookSessionGrain.ToolCallsThatCount);
            if (stretch == loggedStretch)
            {
                await ReportAsync(client, "tool_end", LogWork);
            }

            await ReportAsync(client, "session_end", repo: $"stretch-{stretch}");
            Fixture.AdvanceClock(TimeSpan.FromMinutes(1));
        }

        string[] expected = loggedStretch switch { 0 => ["stretch-1"], 1 => ["stretch-0"], _ => ["stretch-0", "stretch-1"] };
        Assert.Equal(expected, (await EntriesAsync(client)).Select(e => e.Project!).Order());
    }

    // No grain factory at all stands in for a silo that cannot be reached.
    [Fact]
    public async Task ALogbookFailure_DoesNotChangeTheAnswer()
    {
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        http.Items[CanvasMcpKeyGate.CallerItemKey] = new CanvasMcpCaller("u", new CanvasAgent { Id = "a", Name = "Claude" });
        http.Request.Body = new MemoryStream("""{"event":"session_start","session":"abcdef12"}"""u8.ToArray());

        var result = await OfficePresenceEndpoint.HandleAsync(http, new OfficePresenceLimiter(), CancellationToken.None);

        Assert.Equal(StatusCodes.Status204NoContent, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
    }

    [Fact]
    public async Task WithoutAFolderName_ItIsNamedAfterItsId()
    {
        var client = await NewAsync();
        await ReportAsync(client, "session_start", repo: null);
        await ReportAsync(client, "tool_end", "Bash", null, LogbookSessionGrain.ToolCallsThatCount);
        await ReportAsync(client, "session_end", repo: null);

        var entry = Assert.Single(await EntriesAsync(client));
        Assert.Equal(("Session beef", (string?)null), (entry.Title, entry.Project));
    }

    [Fact]
    public void AReport_CarriesNothingButTheClosedSet()
    {
        using var body = JsonDocument.Parse("""{"event":"tool_end","session":"abcdef12","tool":"mcp__CANARY__read","prompt":"CANARY","repo":"agent42"}""");

        var report = ExternalPresenceMapper.MapSession(body.RootElement)!;

        Assert.Equal(new LogbookSessionEvent("abcdef12", LogbookSessionEventKind.ToolEnd, "agent42"), report);
        Assert.DoesNotContain("CANARY", JsonSerializer.Serialize(report), StringComparison.Ordinal);
    }
}
