using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Agent42.Tests;

/// <summary>
/// A <see cref="SharedApiFixture"/> with the canvas registrations a production host has (the plain fixture has none, which is
/// why the routes resolve the service optionally). The hub takes a cap of 2 live views per canvas so the cap test is cheap.
/// </summary>
public sealed class CanvasApiFixture : SharedApiFixture
{
    public CanvasService Canvases => App.Services.GetRequiredService<CanvasService>();

    protected override void Configure(WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<ICanvasBlobs, InMemoryCanvasBlobs>();
        builder.Services.AddSingleton(new CanvasEventHub(new CanvasEventHubLimits(PerCanvas: 2)));
        builder.Services.AddCanvasService();
    }
}

/// <summary>
/// The owner API of the Canvas (plan-canvas S7): CRUD, owner scoping, the agent key lifecycle (shown once, regenerate and delete
/// revoke) and the SSE contract (snapshot, then deltas).
/// </summary>
public sealed class CanvasApiTests(CanvasApiFixture fixture) : SharedClusterTests<CanvasApiFixture>(fixture)
{
    private const string IdHeader = "X-MS-CLIENT-PRINCIPAL-ID";

    private HttpClient Client => Fixture.Client;

    private Task<HttpResponseMessage> Send(HttpMethod method, string uri, string user, object? body = null, HttpCompletionOption option = HttpCompletionOption.ResponseContentRead, CancellationToken ct = default)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Add(IdHeader, user);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return Client.SendAsync(request, option, ct);
    }

    private async Task<T> Json<T>(HttpResponseMessage response)
        => (await response.Content.ReadFromJsonAsync<T>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;

    private async Task<string> NewCanvas(string user, string title = "Board")
    {
        var response = await Send(HttpMethod.Post, "/api/canvases", user, new { title });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await Json<CanvasSummaryResponse>(response)).Id;
    }

    private async Task<string> AddWidget(string user, string canvasId, CanvasAuthor? author = null)
    {
        var added = await Fixture.Canvases.AddWidgetAsync(user, author ?? new CanvasAuthor(user, "Owner", CanvasAuthorKind.Owner), canvasId, "text", "T", "hello");
        Assert.True(added.Ok, added.Message);
        return added.Data!.Widget!.Id;
    }

    private async Task<CanvasAgentSaveResponse> NewAgent(string user, string name = "bot", bool all = true, params string[] canvases)
    {
        var response = await Send(HttpMethod.Post, "/api/canvas-agents", user, new { name, allCanvases = all, canvasIds = canvases, canCreate = false });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await Json<CanvasAgentSaveResponse>(response);
    }

    [Fact]
    public async Task Canvas_Crud_RoundTrips()
    {
        const string User = "canvas-api-crud";
        var id = await NewCanvas(User, "First");

        var list = await Json<List<CanvasSummaryResponse>>(await Send(HttpMethod.Get, "/api/canvases", User));
        Assert.Contains(list, c => c.Id == id && c.Title == "First");

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Patch, $"/api/canvases/{id}", User, new { title = "Renamed" })).StatusCode);
        var snapshot = await Json<CanvasSnapshotResponse>(await Send(HttpMethod.Get, $"/api/canvases/{id}", User));
        Assert.Equal("Renamed", snapshot.Title);
        Assert.Empty(snapshot.Widgets);

        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"/api/canvases/{id}", User)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/canvases/{id}", User)).StatusCode);
    }

    // ADR 0166 amendment (retention): off by default, a preset sticks and shows in the list, a non-preset is a 400, 0 turns it off.
    [Fact]
    public async Task Retention_IsOffByDefault_AcceptsAPreset_AndRefusesAnythingElse()
    {
        const string User = "canvas-api-retention";
        var id = await NewCanvas(User);
        var Days = async () => (await Json<List<CanvasSummaryResponse>>(await Send(HttpMethod.Get, "/api/canvases", User))).Single(c => c.Id == id).RetentionDays;
        Assert.Equal(0, await Days());

        var set = await Send(HttpMethod.Put, $"/api/canvases/{id}/retention", User, new { days = 90 });
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        Assert.Equal(90, (await Json<CanvasSummaryResponse>(set)).RetentionDays);
        Assert.Equal(90, await Days());

        var bad = await Send(HttpMethod.Put, $"/api/canvases/{id}/retention", User, new { days = 45 });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(90, await Days());

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Put, $"/api/canvases/{id}/retention", User, new { days = 0 })).StatusCode);
        Assert.Equal(0, await Days());
    }

    [Fact]
    public async Task Create_WithoutTitle_Is400()
    {
        var response = await Send(HttpMethod.Post, "/api/canvases", "canvas-api-bad", new { title = "" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(string.IsNullOrEmpty((await Json<CanvasErrorResponse>(response)).Error));
    }

    // AC14: another user's canvas id is a 404 on every route, never a 403 and never the data.
    [Fact]
    public async Task AnotherUsersCanvas_Is404_OnEveryRoute()
    {
        var id = await NewCanvas("canvas-api-owner-a");
        var widget = await AddWidget("canvas-api-owner-a", id);
        const string Other = "canvas-api-owner-b";

        var routes = new (HttpMethod Method, string Uri, object? Body)[]
        {
            (HttpMethod.Get, $"/api/canvases/{id}", null),
            (HttpMethod.Patch, $"/api/canvases/{id}", new { title = "x" }),
            (HttpMethod.Delete, $"/api/canvases/{id}", null),
            (HttpMethod.Put, $"/api/canvases/{id}/retention", new { days = 30 }),
            (HttpMethod.Get, $"/api/canvases/{id}/events", null),
            (HttpMethod.Get, $"/api/canvases/{id}/widgets/{widget}/content", null),
            (HttpMethod.Put, $"/api/canvases/{id}/widgets/{widget}/content", new { content = "x" }),
            (HttpMethod.Post, $"/api/canvases/{id}/widgets/{widget}/append", new { text = "x" }),
            (HttpMethod.Patch, $"/api/canvases/{id}/widgets/{widget}", new { x = 1 }),
            (HttpMethod.Delete, $"/api/canvases/{id}/widgets/{widget}", null),
        };
        foreach (var (method, uri, body) in routes)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await Send(method, uri, Other, body)).StatusCode);
        }

        var theirs = await Json<List<CanvasSummaryResponse>>(await Send(HttpMethod.Get, "/api/canvases", Other));
        Assert.DoesNotContain(theirs, c => c.Id == id);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"/api/canvases/{id}", "canvas-api-owner-a")).StatusCode);
    }

    // ADR 0166 amendment (sub-actors): the owner page learns the creator's actor, and a widget without one carries none.
    [Fact]
    public async Task WidgetResponse_CarriesTheActor_AndOmitsItWhenThereIsNone()
    {
        const string User = "canvas-api-actor";
        var id = await NewCanvas(User);
        var agent = await NewAgent(User);
        await AddWidget(User, id, new CanvasAuthor(agent.Agent.Id, "bot", CanvasAuthorKind.Agent, "reviewer"));
        await AddWidget(User, id, new CanvasAuthor(agent.Agent.Id, "bot", CanvasAuthorKind.Agent));

        var snapshot = await Json<CanvasSnapshotResponse>(await Send(HttpMethod.Get, $"/api/canvases/{id}", User));

        Assert.Single(snapshot.Widgets, w => w.Actor == "reviewer");
        Assert.Single(snapshot.Widgets, w => w.Actor is null);
        Assert.All(snapshot.Widgets, w => Assert.Equal(agent.Agent.Id, w.AuthorId));
    }

    // AC7: the owner may move, retitle, edit and delete a widget an agent authored.
    [Fact]
    public async Task Owner_CanEditAndDelete_AnAgentAuthoredWidget()
    {
        const string User = "canvas-api-agentwidget";
        var id = await NewCanvas(User);
        var agent = await NewAgent(User);
        var widget = await AddWidget(User, id, new CanvasAuthor(agent.Agent.Id, "bot", CanvasAuthorKind.Agent));

        var snapshot = await Json<CanvasSnapshotResponse>(await Send(HttpMethod.Get, $"/api/canvases/{id}", User));
        var shown = Assert.Single(snapshot.Widgets);
        Assert.Equal((agent.Agent.Id, "bot", "Agent", "text", 5), (shown.AuthorId, shown.AuthorName, shown.AuthorKind, shown.Kind, shown.ContentBytes));

        var moved = await Send(HttpMethod.Patch, $"/api/canvases/{id}/widgets/{widget}", User, new { title = "Mine", x = 2, y = 3, w = 4, h = 5, z = 9 });
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        var widgetNow = (await Json<CanvasChangeResponse>(moved)).Widget!;
        Assert.Equal(("Mine", 2, 3, 4, 5, 9), (widgetNow.Title, widgetNow.X, widgetNow.Y, widgetNow.W, widgetNow.H, widgetNow.Z));

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Put, $"/api/canvases/{id}/widgets/{widget}/content", User, new { content = "edited" })).StatusCode);
        var content = await Send(HttpMethod.Get, $"/api/canvases/{id}/widgets/{widget}/content", User);
        Assert.Equal("edited", await content.Content.ReadAsStringAsync());
        Assert.Equal("nosniff", Assert.Single(content.Headers.GetValues("X-Content-Type-Options")));

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Delete, $"/api/canvases/{id}/widgets/{widget}", User)).StatusCode);
        Assert.Empty((await Json<CanvasSnapshotResponse>(await Send(HttpMethod.Get, $"/api/canvases/{id}", User))).Widgets);
    }

    // ADR 0166 amendment (log append): the owner appends to a log (even one an agent wrote), and a non-log, an empty or an oversize text is a 400.
    [Fact]
    public async Task Owner_CanAppendToALog_AndBadAppendsAre400()
    {
        const string User = "canvas-api-append";
        var id = await NewCanvas(User);
        var added = await Fixture.Canvases.AddWidgetAsync(
            User, new CanvasAuthor(User, "Owner", CanvasAuthorKind.Owner), id, "log", "Run", "one\ntwo");
        var log = added.Data!.Widget!.Id;
        var text = await AddWidget(User, id);

        var appended = await Send(HttpMethod.Post, $"/api/canvases/{id}/widgets/{log}/append", User, new { text = "three\nfour" });

        Assert.Equal(HttpStatusCode.OK, appended.StatusCode);
        Assert.Equal(2, (await Json<CanvasChangeResponse>(appended)).Widget!.Rev);
        var content = await Send(HttpMethod.Get, $"/api/canvases/{id}/widgets/{log}/content", User);
        Assert.Equal("one\ntwo\nthree\nfour", await content.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, $"/api/canvases/{id}/widgets/{text}/append", User, new { text = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, $"/api/canvases/{id}/widgets/{log}/append", User, new { text = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, $"/api/canvases/{id}/widgets/{log}/append", User, new { text = new string('x', 9000) })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/api/canvases/{id}/widgets/nope/append", User, new { text = "x" })).StatusCode);
    }

    // Widget expiry: a TTL-only PATCH works, both fields appear only when set, a question keeps its own expiresUtc and never carries them.
    [Fact]
    public async Task Patch_TtlOnly_Succeeds_AndWidgetResponse_Shapes()
    {
        const string User = "canvas-api-expiry";
        var id = await NewCanvas(User);
        var widget = await AddWidget(User, id);
        var owner = new CanvasAuthor(User, "Owner", CanvasAuthorKind.Owner);
        var question = (await Fixture.Canvases.AddWidgetAsync(
            User, owner, id, "question", "Q",
            """{"prompt":"Go?","type":"choice","choices":[{"id":"y","label":"Yes"},{"id":"n","label":"No"}],"expiresInMinutes":60}""")).Data!.Widget!.Id;

        var before = (await Json<CanvasSnapshotResponse>(await Send(HttpMethod.Get, $"/api/canvases/{id}", User))).Widgets;
        Assert.All(before, w => Assert.Equal((null, null), (w.ExpireAfterHours, w.RemoveAfterUtc)));

        var set = await Send(HttpMethod.Patch, $"/api/canvases/{id}/widgets/{widget}", User, new { expireAfterHours = 48 });

        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        var armed = (await Json<CanvasChangeResponse>(set)).Widget!;
        Assert.Equal((48, null), (armed.ExpireAfterHours, armed.ExpiresUtc));
        Assert.NotNull(armed.RemoveAfterUtc);

        var after = (await Json<CanvasSnapshotResponse>(await Send(HttpMethod.Get, $"/api/canvases/{id}", User))).Widgets;
        var q = after.Single(w => w.Id == question);
        Assert.Equal((null, null), (q.ExpireAfterHours, q.RemoveAfterUtc));
        Assert.NotNull(q.ExpiresUtc);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Patch, $"/api/canvases/{id}/widgets/{question}", User, new { expireAfterHours = 3 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Patch, $"/api/canvases/{id}/widgets/{widget}", User, new { expireAfterHours = -1 })).StatusCode);

        var cleared = (await Json<CanvasChangeResponse>(await Send(HttpMethod.Patch, $"/api/canvases/{id}/widgets/{widget}", User, new { expireAfterHours = 0 }))).Widget!;
        Assert.Equal((null, null), (cleared.ExpireAfterHours, cleared.RemoveAfterUtc));

        var both = await Send(HttpMethod.Patch, $"/api/canvases/{id}/widgets/{widget}", User, new { title = "Both", expireAfterHours = 2 });
        var bothWidget = (await Json<CanvasChangeResponse>(both)).Widget!;
        Assert.Equal(("Both", 2), (bothWidget.Title, bothWidget.ExpireAfterHours));
    }

    // Tags and times (ADR 0166 amendment): the response carries tags, createdUtc and updatedUtc only when known; a tags-only PATCH works,
    // normalises, clears with [] and refuses bad input; the owner's edit then locks an agent out.
    [Fact]
    public async Task Patch_Tags_AndResponse_Shape()
    {
        const string User = "canvas-api-tags";
        var id = await NewCanvas(User);
        var widget = await AddWidget(User, id);

        var plain = (await Json<CanvasSnapshotResponse>(await Send(HttpMethod.Get, $"/api/canvases/{id}", User))).Widgets.Single();
        Assert.Null(plain.Tags);
        Assert.NotNull(plain.CreatedUtc);
        Assert.NotNull(plain.UpdatedUtc);

        var set = await Send(HttpMethod.Patch, $"/api/canvases/{id}/widgets/{widget}", User, new { tags = new[] { " Ops ", "Build:CI", "ops" } });

        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        Assert.Equal(["ops", "build:ci"], (await Json<CanvasChangeResponse>(set)).Widget!.Tags);

        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Patch, $"/api/canvases/{id}/widgets/{widget}", User, new { tags = new[] { "<b>" } })).StatusCode);

        var cleared = (await Json<CanvasChangeResponse>(await Send(HttpMethod.Patch, $"/api/canvases/{id}/widgets/{widget}", User, new { tags = Array.Empty<string>() }))).Widget!;
        Assert.Null(cleared.Tags);
    }

    [Fact]
    public async Task Patch_Tags_OwnerEditLocksAnAgentOut()
    {
        const string User = "canvas-api-tags-lock";
        var id = await NewCanvas(User);
        var agent = await Fixture.Cluster.GrainFactory.GetGrain<ICanvasAgentRegistryGrain>(User).MintAsync(new CanvasAgentSpec { Name = "bot", AllCanvases = true });
        var author = new CanvasAuthor(agent.Agent!.Id, "bot", CanvasAuthorKind.Agent);
        var widget = await AddWidget(User, id, author);

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Patch, $"/api/canvases/{id}/widgets/{widget}", User, new { tags = new[] { "mine" } })).StatusCode);

        var refused = await Fixture.Canvases.SetWidgetTagsAsync(User, author, id, widget, ["agent"]);
        Assert.Equal(CanvasOutcome.Forbidden, refused.Status);
    }

    [Fact]
    public async Task PatchWidget_WithNothing_Is400_AndOutOfGrid_Is400()
    {
        const string User = "canvas-api-patch";
        var id = await NewCanvas(User);
        var widget = await AddWidget(User, id);

        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Patch, $"/api/canvases/{id}/widgets/{widget}", User, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Patch, $"/api/canvases/{id}/widgets/{widget}", User, new { x = -CanvasLimits.MaxCoordinate - 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Patch, $"/api/canvases/{id}/widgets/{widget}", User, new { x = -5, y = -7 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Patch, $"/api/canvases/{id}/widgets/nope", User, new { x = 1 })).StatusCode);
    }

    [Fact]
    public async Task AgentKey_IsShownOnce_NeverListed_AndResolvesViaTheDirectory()
    {
        const string User = "canvas-api-key";
        var minted = await NewAgent(User, "writer", all: false, "c1");
        Assert.StartsWith("sk_canvas_", minted.ApiKey, StringComparison.Ordinal);
        Assert.False(minted.Agent.AllCanvases);
        Assert.Equal(["c1"], minted.Agent.CanvasIds);

        var resolved = await Cluster.GrainFactory.GetGrain<ICanvasKeyDirectoryGrain>(ApiKey.Hash(minted.ApiKey!)).ResolveAsync();
        Assert.Equal((User, minted.Agent.Id), (resolved!.UserId, resolved.AgentId));

        var listResponse = await Send(HttpMethod.Get, "/api/canvas-agents", User);
        var text = await listResponse.Content.ReadAsStringAsync();
        Assert.Contains(minted.Agent.Id, text, StringComparison.Ordinal);
        Assert.DoesNotContain(minted.ApiKey!, text, StringComparison.Ordinal);
        Assert.DoesNotContain("keyHash", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ApiKey.Hash(minted.ApiKey!), text, StringComparison.Ordinal);

        var update = await Send(HttpMethod.Patch, $"/api/canvas-agents/{minted.Agent.Id}", User, new { name = "renamed", allCanvases = true, canCreate = true });
        var updated = await Json<CanvasAgentSaveResponse>(update);
        Assert.Null(updated.ApiKey);
        Assert.Equal(("renamed", true, true), (updated.Agent.Name, updated.Agent.AllCanvases, updated.Agent.CanCreate));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Patch, "/api/canvas-agents/nope", User, new { name = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/api/canvas-agents", User, new { name = " " })).StatusCode);
    }

    [Fact]
    public async Task Regenerate_InvalidatesTheOldKey_AndShowsTheNewOneOnce()
    {
        const string User = "canvas-api-regen";
        var minted = await NewAgent(User);
        var response = await Send(HttpMethod.Post, $"/api/canvas-agents/{minted.Agent.Id}/regenerate-key", User);
        var fresh = await Json<CanvasAgentSaveResponse>(response);

        Assert.NotNull(fresh.ApiKey);
        Assert.NotEqual(minted.ApiKey, fresh.ApiKey);
        Assert.Null(await Cluster.GrainFactory.GetGrain<ICanvasKeyDirectoryGrain>(ApiKey.Hash(minted.ApiKey!)).ResolveAsync());
        Assert.NotNull(await Cluster.GrainFactory.GetGrain<ICanvasKeyDirectoryGrain>(ApiKey.Hash(fresh.ApiKey!)).ResolveAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "/api/canvas-agents/nope/regenerate-key", User)).StatusCode);
    }

    [Fact]
    public async Task DeleteAgent_RevokesItsKey_AndOnlyTheOwnersAgentsAreListed()
    {
        const string User = "canvas-api-delagent";
        var minted = await NewAgent(User);
        Assert.Empty(await Json<List<CanvasAgentResponse>>(await Send(HttpMethod.Get, "/api/canvas-agents", "canvas-api-delagent-other")));

        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"/api/canvas-agents/{minted.Agent.Id}", User)).StatusCode);
        Assert.Null(await Cluster.GrainFactory.GetGrain<ICanvasKeyDirectoryGrain>(ApiKey.Hash(minted.ApiKey!)).ResolveAsync());
        Assert.Empty(await Json<List<CanvasAgentResponse>>(await Send(HttpMethod.Get, "/api/canvas-agents", User)));
    }

    [Fact]
    public async Task WidgetCap_IsRefusedWith409()
    {
        const string User = "canvas-api-cap";
        var id = await NewCanvas(User);
        for (var i = 0; i < CanvasLimits.MaxWidgetsPerCanvas; i++)
        {
            await AddWidget(User, id);
        }

        var over = await Fixture.Canvases.AddWidgetAsync(User, new CanvasAuthor(User, "Owner", CanvasAuthorKind.Owner), id, "text", "T", "x");
        Assert.Equal(CanvasOutcome.LimitReached, over.Status);

        // The owner API maps the same refusal (a canvas cap here: the per-user limit of canvases).
        var user2 = "canvas-api-cap2";
        for (var i = 0; i < CanvasLimits.MaxCanvasesPerUser; i++)
        {
            await NewCanvas(user2);
        }

        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, "/api/canvases", user2, new { title = "one too many" })).StatusCode);
    }

    [Fact]
    public async Task Events_SendSnapshotThenALiveDelta()
    {
        const string User = "canvas-api-sse";
        var id = await NewCanvas(User);
        using var cts = new CancellationTokenSource(TestWait.DefaultTimeout);
        using var response = await Send(HttpMethod.Get, $"/api/canvases/{id}/events", User, option: HttpCompletionOption.ResponseHeadersRead, ct: cts.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));

        var (name, data) = await ReadEventAsync(reader, cts.Token);
        Assert.Equal("snapshot", name);
        var snapshot = JsonDocument.Parse(data).RootElement;
        var snapshotRev = snapshot.GetProperty("rev").GetInt32();
        Assert.Equal(0, snapshot.GetProperty("widgets").GetArrayLength());

        var widgetId = await AddWidget(User, id);
        var (deltaName, deltaData) = await ReadEventAsync(reader, cts.Token);
        var delta = JsonDocument.Parse(deltaData).RootElement;
        Assert.Equal("widget-added", deltaName);
        Assert.True(delta.GetProperty("rev").GetInt32() > snapshotRev);
        Assert.Equal(widgetId, delta.GetProperty("widget").GetProperty("id").GetString());
        Assert.False(delta.GetProperty("widget").TryGetProperty("contentBlobKey", out _));
    }

    [Fact]
    public async Task Events_OverTheViewerCap_Is429()
    {
        const string User = "canvas-api-ssecap";
        var id = await NewCanvas(User);
        using var cts = new CancellationTokenSource(TestWait.DefaultTimeout);
        var open = new List<HttpResponseMessage>();
        try
        {
            for (var i = 0; i < 2; i++)
            {
                var ok = await Send(HttpMethod.Get, $"/api/canvases/{id}/events", User, option: HttpCompletionOption.ResponseHeadersRead, ct: cts.Token);
                open.Add(ok);
                Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            }

            var refused = await Send(HttpMethod.Get, $"/api/canvases/{id}/events", User, option: HttpCompletionOption.ResponseHeadersRead, ct: cts.Token);
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        }
        finally
        {
            open.ForEach(r => r.Dispose());
        }
    }

    // ---- the question widget (ADR 0168): the owner answers, nobody else ----

    private const string QuestionContent = "{\"prompt\":\"Deploy?\",\"type\":\"choice\",\"choices\":[{\"id\":\"yes\",\"label\":\"Yes\"},{\"id\":\"no\",\"label\":\"No\"}]}";

    private async Task<(string Canvas, string Widget)> AskAsync(string user)
    {
        var canvas = await NewCanvas(user);
        var agent = await NewAgent(user, "Scout");
        var added = await Fixture.Canvases.AddWidgetAsync(user, new CanvasAuthor(agent.Agent.Id, "Scout", CanvasAuthorKind.Agent), canvas, "question", "Deploy?", QuestionContent);
        Assert.True(added.Ok, added.Message);
        return (canvas, added.Data!.Widget!.Id);
    }

    [Fact]
    public async Task AnswerRoute_TheOwnerAnswers_FirstWins_AndTheSnapshotNeverCarriesTheAnswerText()
    {
        const string User = "canvas-api-answer";
        var (canvas, widget) = await AskAsync(User);
        var route = $"/api/canvases/{canvas}/widgets/{widget}/answer";

        var stale = await Send(HttpMethod.Post, route, User, new { rev = 7, answer = "yes" });
        var invalid = await Send(HttpMethod.Post, route, User, new { rev = 1, answer = "maybe" });
        var ok = await Send(HttpMethod.Post, route, User, new { rev = 1, answer = "yes" });
        var again = await Send(HttpMethod.Post, route, User, new { rev = 1, answer = "yes" });
        var different = await Send(HttpMethod.Post, route, User, new { rev = 1, answer = "no" });

        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("answered", (await Json<CanvasChangeResponse>(ok)).Widget!.QuestionState);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, different.StatusCode);

        var read = await Json<CanvasAnswerResponse>(await Send(HttpMethod.Get, route, User));
        Assert.Equal(("answered", "yes", 1), (read.State, read.Answer!.Value.GetProperty("choice").GetString(), read.AnsweredRev));
        var snapshot = await Send(HttpMethod.Get, $"/api/canvases/{canvas}", User);
        var text = await snapshot.Content.ReadAsStringAsync();
        Assert.Contains("\"questionState\":\"answered\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("choice", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnswerRoute_Decline_IsFinal()
    {
        const string User = "canvas-api-decline";
        var (canvas, widget) = await AskAsync(User);
        var route = $"/api/canvases/{canvas}/widgets/{widget}/answer";

        var declined = await Send(HttpMethod.Post, route, User, new { rev = 1, declined = true });
        var late = await Send(HttpMethod.Post, route, User, new { rev = 1, answer = "yes" });

        Assert.Equal("declined", (await Json<CanvasChangeResponse>(declined)).Widget!.QuestionState);
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
    }

    [Fact]
    public async Task AnswerRoute_AnotherUsersCanvas_IsA404_ForTheAnswerAndTheRead()
    {
        var (canvas, widget) = await AskAsync("canvas-api-owner-q");
        var route = $"/api/canvases/{canvas}/widgets/{widget}/answer";

        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, route, "canvas-api-intruder-q", new { rev = 1, answer = "yes" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, route, "canvas-api-intruder-q")).StatusCode);
        Assert.Equal("open", (await Json<CanvasAnswerResponse>(await Send(HttpMethod.Get, route, "canvas-api-owner-q"))).State);
    }

    [Fact]
    public async Task AnswerRoute_OnAWidgetThatIsNotAQuestion_IsA404()
    {
        const string User = "canvas-api-answer-text";
        var canvas = await NewCanvas(User);
        var widget = await AddWidget(User, canvas);

        var response = await Send(HttpMethod.Post, $"/api/canvases/{canvas}/widgets/{widget}/answer", User, new { rev = 1, answer = "yes" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // Reads one SSE frame (skipping keep-alive comments) as (event name, data line).
    private static async Task<(string Name, string Data)> ReadEventAsync(StreamReader reader, CancellationToken ct)
    {
        string? name = null;
        string? data = null;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0)
            {
                if (name is not null)
                {
                    return (name, data ?? "");
                }

                continue;
            }

            if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                name = line["event: ".Length..];
            }
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                data = line["data: ".Length..];
            }
        }

        throw new InvalidOperationException("The stream ended before an event arrived.");
    }
}
