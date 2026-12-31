using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.DependencyInjection;

namespace Agent42.Tests;

/// <summary><c>POST /api/logbook/{id}/pin</c> (ADR 0185): a copy of the caller's own entry on the caller's own canvas.</summary>
public sealed class LogbookPinTests(CanvasApiFixture fixture) : SharedClusterTests<CanvasApiFixture>(fixture)
{
    private static CanvasAuthor Owner(string user) => new(user, "Owner", CanvasAuthorKind.Owner);

    private async Task<string> EntryAsync(string user, string title = "Fix the importer", string summary = "It worked.", string outcome = LogbookOutcomes.Partial, DateTimeOffset? finished = null)
        => (await Cluster.GetSiloServiceProvider(Cluster.Primary!.SiloAddress).GetRequiredService<ILogbookWriter>().WriteAsync(
            user, new LogbookWork(LogbookKinds.Agent, title, "k", "Claude", title, summary, outcome)
            {
                FinishedAt = finished ?? new DateTimeOffset(DateTimeOffset.UtcNow.Year, 1, 1, 12, 0, 0, TimeSpan.Zero),
            }))!;

    private async Task<string> CanvasAsync(string user)
        => (await Fixture.Canvases.CreateCanvasAsync(user, Owner(user), "Board")).Data!.Id;

    private async Task<HttpResponseMessage> PinAsync(string user, string id, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/logbook/{id}/pin") { Content = JsonContent.Create(body) };
        request.Headers.Add("X-MS-CLIENT-PRINCIPAL-ID", user);
        return await Fixture.Client.SendAsync(request);
    }

    private async Task<IReadOnlyList<CanvasWidgetRecord>> WidgetsAsync(string user, string canvasId)
        => (await Fixture.Canvases.GetCanvasAsync(user, Owner(user), canvasId)).Data!.Widgets;

    // An unclosed fence would swallow whatever follows it, so the outcome and the link come first.
    [Fact]
    public async Task APinnedEntry_IsAMarkdownWidgetOfTheOwner_WithTheSummaryLast()
    {
        const string user = "logpin-alice";
        var canvas = await CanvasAsync(user);
        var id = await EntryAsync(user, new string('t', LogbookLimits.MaxTitle), "```\nunclosed <b>fence</b>");

        var response = await PinAsync(user, id, new { canvasId = canvas });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var widget = Assert.Single(await WidgetsAsync(user, canvas));
        Assert.Equal(("markdown", CanvasLimits.MaxTitleLength, user), (widget.Kind, widget.Title.Length, widget.AuthorId));
        Assert.Equal($"/canvas/?c={canvas}&w={widget.Id}", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString());
        var content = (await Fixture.Canvases.ReadWidgetContentAsync(user, Owner(user), canvas, widget.Id)).Data!.Content;
        Assert.Equal(
            $"**Partly done** on 1 January {DateTimeOffset.UtcNow.Year} · [Open in the logbook](/office/?view=logbook&log={id})\n\n```\nunclosed <b>fence</b>",
            content);
    }

    [Theory]
    [InlineData(LogbookOutcomes.Unreported, "**Not reported** on")]
    [InlineData(LogbookOutcomes.Done, "**Done** on")]
    public async Task AnEntryWithoutASummary_PinsItsFirstLine(string outcome, string start)
    {
        var user = "logpin-" + outcome;
        var canvas = await CanvasAsync(user);

        await PinAsync(user, await EntryAsync(user, summary: "", outcome: outcome), new { canvasId = canvas });

        var widget = Assert.Single(await WidgetsAsync(user, canvas));
        var content = (await Fixture.Canvases.ReadWidgetContentAsync(user, Owner(user), canvas, widget.Id)).Data!.Content;
        Assert.StartsWith(start, content, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', content);
    }

    // 23:30 UTC on New Year's Eve is New Year's Day in Amsterdam, which is what the logbook shows there.
    [Fact]
    public async Task TheDate_IsTheUsersOwn()
    {
        const string user = "logpin-zone";
        var profile = Cluster.GrainFactory.GetGrain<IUserProfileGrain>(user);
        await profile.SaveAsync(await profile.GetAsync() with { TimeZone = "Europe/Amsterdam" });
        var year = DateTimeOffset.UtcNow.Year;
        var canvas = await CanvasAsync(user);

        await PinAsync(user, await EntryAsync(user, finished: new DateTimeOffset(year - 1, 12, 31, 23, 30, 0, TimeSpan.Zero)), new { canvasId = canvas });

        var widget = Assert.Single(await WidgetsAsync(user, canvas));
        var content = (await Fixture.Canvases.ReadWidgetContentAsync(user, Owner(user), canvas, widget.Id)).Data!.Content;
        Assert.Contains($"on 1 January {year}", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SomeoneElsesEntryOrCanvas_IsNotFound()
    {
        const string alice = "logpin-owner", bob = "logpin-other";
        var (hers, his) = (await CanvasAsync(alice), await CanvasAsync(bob));
        var (entry, other) = (await EntryAsync(alice, "Hers"), await EntryAsync(bob, "His"));

        Assert.Equal(HttpStatusCode.NotFound, (await PinAsync(bob, entry, new { canvasId = his })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PinAsync(bob, other, new { canvasId = hers })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PinAsync(alice, "nonsense", new { canvasId = hers })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PinAsync(alice, entry, new { })).StatusCode);
        Assert.Empty(await WidgetsAsync(alice, hers));
        Assert.Empty(await WidgetsAsync(bob, his));
    }

    [Fact]
    public async Task AFullCanvas_SaysSo()
    {
        const string user = "logpin-full";
        var canvas = await CanvasAsync(user);
        for (var i = 0; i < CanvasLimits.MaxWidgetsPerCanvas; i++)
        {
            Assert.True((await Fixture.Canvases.AddWidgetAsync(user, Owner(user), canvas, "text", "t", "x")).Ok);
        }

        var response = await PinAsync(user, await EntryAsync(user), new { canvasId = canvas });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.NotEmpty((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!);
    }
}

/// <summary>A host without canvases still has a logbook.</summary>
public sealed class LogbookPinWithoutCanvasTests(SharedApiFixture fixture) : SharedClusterTests<SharedApiFixture>(fixture)
{
    [Fact]
    public async Task PinningAnswersUnavailable()
    {
        using var response = await Fixture.Client.PostAsJsonAsync("/api/logbook/nonsense/pin", new { canvasId = "x" });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }
}
