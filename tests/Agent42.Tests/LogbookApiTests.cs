using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.DependencyInjection;

namespace Agent42.Tests;

/// <summary><c>/api/logbook</c> (ADR 0185): the caller's own entries, filtered and paged across months, and their removal.</summary>
public sealed class LogbookApiTests(SharedApiFixture fixture) : SharedClusterTests<SharedApiFixture>(fixture)
{
    private const string IdHeader = "X-MS-CLIENT-PRINCIPAL-ID";

    private ILogbookWriter Writer => Cluster.GetSiloServiceProvider(Cluster.Primary!.SiloAddress).GetRequiredService<ILogbookWriter>();

    private async Task<HttpResponseMessage> Send(HttpMethod method, string uri, string user, object? body = null)
    {
        var request = new HttpRequestMessage(method, uri) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Add(IdHeader, user);
        return await Fixture.Client.SendAsync(request);
    }

    private async Task<(List<string> Titles, string? Next, JsonElement Page)> ListAsync(string user, string query = "")
    {
        var response = await Send(HttpMethod.Get, "/api/logbook" + query, user);
        response.EnsureSuccessStatusCode();
        var page = await response.Content.ReadFromJsonAsync<JsonElement>();
        return ([.. page.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("title").GetString()!)], page.GetProperty("next").GetString(), page);
    }

    private async Task<string> WriteAsync(string user, string title, DateTimeOffset started, DateTimeOffset finished, LogbookWork? like = null)
        => (await Writer.WriteAsync(user, (like ?? new LogbookWork(LogbookKinds.Fleet, "", "fleet", "Fleet", "", "All good.", LogbookOutcomes.Done)) with
        {
            SourceKey = title,
            Title = title,
            StartedAt = started,
            FinishedAt = finished,
        }))!;

    // A task that begins in one month and ends in the next is stored in the first and finishes after entries of the second.
    [Fact]
    public async Task Paging_AcrossMonths_HasNoGapsOrRepeats()
    {
        const string user = "logbook-api-paging";
        var newYear = new DateTimeOffset(DateTimeOffset.UtcNow.Year, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var expected = new List<string>();
        for (var i = 0; i < 7; i++)
        {
            await WriteAsync(user, $"january-{i}", newYear.AddHours(i + 1), newYear.AddHours(i + 1));
            await WriteAsync(user, $"december-{i}", newYear.AddDays(-2), newYear.AddDays(-2).AddHours(i));
            expected.AddRange([$"january-{i}", $"december-{i}"]);
        }

        await WriteAsync(user, "straddler", newYear.AddHours(-1), newYear.AddDays(2));
        expected.Add("straddler");
        // Two that finished at the same moment.
        await WriteAsync(user, "twin-a", newYear.AddHours(3), newYear.AddHours(3));
        await WriteAsync(user, "twin-b", newYear.AddHours(3), newYear.AddHours(3));
        expected.AddRange(["twin-a", "twin-b"]);

        foreach (var limit in new[] { 1, 3, 8, 100 })
        {
            var seen = new List<string>();
            string? next = null;
            do
            {
                var page = await ListAsync(user, $"?limit={limit}" + (next is null ? "" : "&before=" + Uri.EscapeDataString(next)));
                Assert.True(page.Titles.Count <= limit);
                seen.AddRange(page.Titles);
                next = page.Next;
            }
            while (next is not null && seen.Count < 100);

            Assert.Equal(expected.Order(), seen.Order());
        }
    }

    [Fact]
    public async Task Filters_NarrowTheList()
    {
        const string user = "logbook-api-filter";
        var now = DateTimeOffset.UtcNow;
        await WriteAsync(user, "Refactor the parser", now, now, new LogbookWork(LogbookKinds.Agent, "", "k1", "Claude", "", "Fixed the LEXER too", LogbookOutcomes.Partial) { Project = "agent42" });
        await WriteAsync(user, "Water the plants", now, now, new LogbookWork(LogbookKinds.Reminder, "", "reminder", "Reminder", "", "Done", LogbookOutcomes.Done));

        Assert.Equal(["Refactor the parser"], (await ListAsync(user, "?q=lexer")).Titles);
        Assert.Equal(["Refactor the parser"], (await ListAsync(user, "?q=claude")).Titles);
        Assert.Equal(["Water the plants"], (await ListAsync(user, "?kind=reminder")).Titles);
        Assert.Equal(["Refactor the parser"], (await ListAsync(user, "?outcome=partial")).Titles);
        Assert.Equal(["Refactor the parser"], (await ListAsync(user, "?project=agent42")).Titles);
        Assert.Empty((await ListAsync(user, "?q=lexer&kind=reminder")).Titles);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Get, "/api/logbook?before=nonsense", user)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Get, "/api/logbook?q=" + new string('x', 201), user)).StatusCode);
    }

    [Fact]
    public async Task AnotherUser_CannotReadOrDeleteIt()
    {
        var now = DateTimeOffset.UtcNow;
        var id = await WriteAsync("logbook-api-alice", "Private", now, now);

        Assert.Empty((await ListAsync("logbook-api-bob")).Titles);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, "/api/logbook/" + id, "logbook-api-bob")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Delete, "/api/logbook/" + id, "logbook-api-bob")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, "/api/logbook", "logbook-api-bob")).StatusCode);

        Assert.Equal(["Private"], (await ListAsync("logbook-api-alice")).Titles);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/api/logbook/" + id, "logbook-api-alice")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, "/api/logbook/" + id, "logbook-api-alice")).StatusCode);
        Assert.Empty((await ListAsync("logbook-api-alice")).Titles);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Delete, "/api/logbook/nonsense", "logbook-api-alice")).StatusCode);
    }

    [Fact]
    public async Task Seen_ComesBackWithTheList()
    {
        const string user = "logbook-api-seen";
        Assert.Equal(JsonValueKind.Null, (await ListAsync(user)).Page.GetProperty("lastSeenAt").ValueKind);
        var at = DateTimeOffset.UtcNow.AddMinutes(-1);

        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Post, "/api/logbook/seen", user, new { at })).StatusCode);

        Assert.Equal(at, (await ListAsync(user)).Page.GetProperty("lastSeenAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task DeletingAChat_DeletesItsEntries()
    {
        const string user = "logbook-api-chat";
        var now = DateTimeOffset.UtcNow;
        var work = new LogbookWork(LogbookKinds.Reminder, "", "reminder", "Reminder", "", "Done", LogbookOutcomes.Done);
        await WriteAsync(user, "from the chat", now, now, work with { SourceConversationId = "gone" });
        await WriteAsync(user, "from another", now, now, work with { SourceConversationId = "stays" });

        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, "/api/conversations/gone", user)).StatusCode);

        Assert.Equal(["from another"], (await ListAsync(user)).Titles);
    }
}
