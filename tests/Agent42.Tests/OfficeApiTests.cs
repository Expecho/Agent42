using System.Net;
using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Agent42.Tests;

/// <summary>A host whose hub pings every 150 ms, so the keep-alive test does not wait 15 s.</summary>
public sealed class OfficeApiFixture : SharedApiFixture
{
    public OfficePresenceHub Hub { get; } = new(new OfficeHubOptions(PingInterval: TimeSpan.FromMilliseconds(150)));

    protected override void Configure(WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton(Hub);
        builder.Services.AddSingleton<IOfficeActivity>(Hub);
    }
}

/// <summary><c>/api/office/*</c> (ADR 0173): owner-scoped, snapshot first then signals exactly once, a named ping, a read-only roster.</summary>
public sealed class OfficeApiTests(OfficeApiFixture fixture) : SharedClusterTests<OfficeApiFixture>(fixture)
{
    private const string IdHeader = "X-MS-CLIENT-PRINCIPAL-ID";

    private HttpClient Client => Fixture.Client;

    private OfficePresenceHub Hub => Fixture.Hub;

    private Task<HttpResponseMessage> Get(string uri, string user, CancellationToken ct = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Add(IdHeader, user);
        return Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    [Fact]
    public async Task Timeline_IsTheCallersOwn_AndClears()
    {
        var mine = Fixture.Cluster.GrainFactory.GetGrain<Agent42.Agents.IOfficeTimelineGrain>("timeline-api-a");
        await mine.AppendAsync([new Agent42.Agents.OfficeTimelineEntry(
            DateTimeOffset.UtcNow.AddSeconds(-1), "agent:a1", "stored", "Scribe", Agent42.Agents.OfficeTimelineEvents.Finished)]);

        Assert.Contains("\"name\":\"Scribe\"", await (await Get("/api/office/timeline", "timeline-api-a")).Content.ReadAsStringAsync());
        Assert.Equal("[]", await (await Get("/api/office/timeline", "timeline-api-b")).Content.ReadAsStringAsync());

        var clear = new HttpRequestMessage(HttpMethod.Delete, "/api/office/timeline");
        clear.Headers.Add(IdHeader, "timeline-api-a");
        Assert.Equal(System.Net.HttpStatusCode.NoContent, (await Client.SendAsync(clear)).StatusCode);
        Assert.Empty(await mine.ListAsync());
    }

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

        throw new InvalidOperationException("The stream ended.");
    }

    private static OfficeSignal Sig(string id, string state = OfficeStates.Working)
        => new(id, OfficeAvatarKinds.Stored, id, state, OfficeStations.Desk);

    private async Task<JsonElement> SnapshotOf(string user)
    {
        using var response = await Get("/api/office/snapshot", user);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    [Fact]
    public async Task Stream_IsScopedToTheCaller()
    {
        using var cts = new CancellationTokenSource(TestWait.DefaultTimeout);
        using var response = await Get("/api/office/stream", "office-scope-a", cts.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
        Assert.Equal("snapshot", (await ReadEventAsync(reader, cts.Token)).Name);

        Hub.Report("office-scope-b", Sig("agent:theirs"));
        Hub.Report("office-scope-a", Sig("agent:mine"));

        // B's signal was reported first; if it leaked, it would be the next signal frame.
        var (name, data) = await NextSignalAsync(reader, cts.Token);
        Assert.Equal("signal", name);
        Assert.Equal("agent:mine", JsonDocument.Parse(data).RootElement.GetProperty("avatarId").GetString());
    }

    [Fact]
    public async Task Stream_SnapshotThenLive_ExactlyOnce()
    {
        const string User = "office-once";
        Hub.Report(User, new OfficeSignal("fleet:t:before", OfficeAvatarKinds.Fleet, "Before", OfficeStates.Working, OfficeStations.Desk, Group: "t"));
        using var cts = new CancellationTokenSource(TestWait.DefaultTimeout);
        using var response = await Get("/api/office/stream", User, cts.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));

        var (first, snapshotData) = await ReadEventAsync(reader, cts.Token);
        Assert.Equal("snapshot", first);
        var snapshot = JsonDocument.Parse(snapshotData).RootElement;
        Assert.Contains(snapshot.GetProperty("avatars").EnumerateArray(), a => a.GetProperty("avatarId").GetString() == "fleet:t:before");

        Hub.Report(User, Sig("agent:after"));
        var (_, data) = await NextSignalAsync(reader, cts.Token);
        var signal = JsonDocument.Parse(data).RootElement;
        Assert.Equal("agent:after", signal.GetProperty("avatarId").GetString());
        Assert.True(signal.GetProperty("seq").GetInt64() > snapshot.GetProperty("seq").GetInt64());
    }

    [Fact]
    public async Task Stream_SendsPing_AndEndsOnAbort()
    {
        using var cts = new CancellationTokenSource(TestWait.DefaultTimeout);
        using var response = await Get("/api/office/stream", "office-ping", cts.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
        Assert.Equal("snapshot", (await ReadEventAsync(reader, cts.Token)).Name);
        Assert.Equal("ping", (await ReadEventAsync(reader, cts.Token)).Name);
        Assert.Equal(1, Hub.SubscriberCount("office-ping"));

        response.Dispose();
        await TestWait.WaitUntilAsync(() => Hub.SubscriberCount("office-ping") == 0);
    }

    [Fact]
    public async Task Stream_RefusesAFifthViewer()
    {
        using var cts = new CancellationTokenSource(TestWait.DefaultTimeout);
        var open = new List<HttpResponseMessage>();
        try
        {
            for (var i = 0; i < Hub.Options.SubscribersPerUser; i++)
            {
                var ok = await Get("/api/office/stream", "office-cap", cts.Token);
                open.Add(ok);
                Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            }

            using var refused = await Get("/api/office/stream", "office-cap", cts.Token);
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        }
        finally
        {
            open.ForEach(r => r.Dispose());
        }
    }

    [Fact]
    public async Task Snapshot_ProjectsRosterWithoutSecretsOrPrompts()
    {
        const string User = "office-roster";
        var grains = Fixture.Cluster.GrainFactory;
        await grains.GetGrain<IAgentRegistryGrain>(User).SaveAsync(
            new AgentDefinition("", "Scribe", "DESCRIPTION-CANARY", "gpt-4o", "SYSTEM-PROMPT-CANARY", default, default));
        await grains.GetGrain<ICanvasAgentRegistryGrain>(User).MintAsync(new CanvasAgentSpec { Name = "Plotter", AllCanvases = true });

        using var response = await Get("/api/office/snapshot", User);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("SYSTEM-PROMPT-CANARY", raw);
        Assert.DoesNotContain("DESCRIPTION-CANARY", raw);
        Assert.DoesNotContain("keyHash", raw, StringComparison.OrdinalIgnoreCase);
        var avatars = JsonDocument.Parse(raw).RootElement.GetProperty("avatars").EnumerateArray().ToList();
        Assert.Contains(avatars, a => a.GetProperty("name").GetString() == "Scribe" && a.GetProperty("avatarKind").GetString() == OfficeAvatarKinds.Stored);
        Assert.Contains(avatars, a => a.GetProperty("name").GetString() == "Plotter" && a.GetProperty("avatarKind").GetString() == OfficeAvatarKinds.Canvas);
    }

    [Fact]
    public async Task Snapshot_ShowsAnActorUnderALiveParent_AndDropsOneWithoutAParentOrWhoseAgentIsGone()
    {
        const string User = "office-actors";
        var registry = Fixture.Cluster.GrainFactory.GetGrain<ICanvasAgentRegistryGrain>(User);
        var live = (await registry.MintAsync(new CanvasAgentSpec { Name = "Claude", AllCanvases = true })).Agent!;
        var gone = (await registry.MintAsync(new CanvasAgentSpec { Name = "Gone", AllCanvases = true })).Agent!;
        OfficeSignal Under(string id, string name)
            => new(OfficeIds.CanvasActor(id, name), OfficeAvatarKinds.CanvasActor, name, OfficeStates.Working, OfficeStations.Whiteboard, "markdown", Parent: OfficeIds.CanvasAgent(id));
        Hub.Report(User, Under(live.Id, "reviewer"));
        Hub.Report(User, Under(gone.Id, "orphan"));
        Hub.Report(User, Under("never-existed", "ghost"));
        await registry.DeleteAsync(gone.Id);

        using var response = await Get("/api/office/snapshot", User);
        var ids = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("avatars").EnumerateArray()
            .Select(a => a.GetProperty("avatarId").GetString()).ToList();

        Assert.Contains(OfficeIds.CanvasActor(live.Id, "reviewer"), ids);
        Assert.DoesNotContain(OfficeIds.CanvasActor(gone.Id, "orphan"), ids);
        Assert.DoesNotContain(OfficeIds.CanvasActor("never-existed", "ghost"), ids);
    }

    [Fact]
    public async Task Snapshot_DoesNotSeedTheResearchAgent()
    {
        const string User = "office-noseed";
        await SnapshotOf(User);
        var stored = await Fixture.Cluster.GrainFactory.GetGrain<IAgentRegistryGrain>(User).GetAllAsync();
        Assert.DoesNotContain(stored, a => a.Kind == AgentKinds.Research);
    }

    [Fact]
    public async Task Snapshot_OverlaysTheHubStateOnTheRoster_AndKeepsHubOnlyAvatars()
    {
        const string User = "office-overlay";
        var grains = Fixture.Cluster.GrainFactory;
        var saved = await grains.GetGrain<IAgentRegistryGrain>(User).SaveAsync(
            new AgentDefinition("", "Scribe", "", "gpt-4o", "sys", default, default));
        var id = OfficeIds.Agent(saved.Agent.Id);
        Hub.Report(User, new OfficeSignal(id, OfficeAvatarKinds.Stored, "stale-name", OfficeStates.Working, OfficeStations.Library, "Web search"));
        Hub.Report(User, new OfficeSignal("room:t1:root", OfficeAvatarKinds.Room, "Fleet task", OfficeStates.Working, OfficeStations.TeamRoom, Group: "t1"));
        Hub.Report(User, new OfficeSignal("agent:deleted", OfficeAvatarKinds.Stored, "Ghost", OfficeStates.Working, OfficeStations.Desk));

        var avatars = (await SnapshotOf(User)).GetProperty("avatars").EnumerateArray().ToList();
        var mine = avatars.Single(a => a.GetProperty("avatarId").GetString() == id);
        Assert.Equal("Scribe", mine.GetProperty("name").GetString());
        Assert.Equal(OfficeStates.Working, mine.GetProperty("state").GetString());
        Assert.Equal("Web search", mine.GetProperty("label").GetString());
        Assert.Contains(avatars, a => a.GetProperty("avatarId").GetString() == "room:t1:root");
        Assert.DoesNotContain(avatars, a => a.GetProperty("avatarId").GetString() == "agent:deleted");
    }

    [Fact]
    public async Task Snapshot_IncludesInFlightFleetWork()
    {
        const string User = "office-fleet";
        var mapper = new OfficeFleetMapper("task9");
        foreach (var (type, data) in new (string, object)[]
        {
            ("task.started", new { taskId = "task9", task = "SECRET" }),
            ("team.started", new { teamId = "team-1", depth = 0 }),
            ("agent.started", new { teamId = "team-1", executorId = "Writer_1", agent = "Writer" }),
            ("tool.call", new { teamId = "team-1", executorId = "Writer_1", agent = "Writer", name = "web_search", arguments = "SECRET" }),
        })
        {
            foreach (var signal in mapper.Map(type, JsonSerializer.SerializeToNode(data)))
            {
                Hub.Report(User, signal);
            }
        }

        var raw = (await SnapshotOf(User)).GetRawText();
        Assert.DoesNotContain("SECRET", raw);
        var avatars = JsonDocument.Parse(raw).RootElement.GetProperty("avatars").EnumerateArray().ToList();
        Assert.Contains(avatars, a => a.GetProperty("avatarKind").GetString() == "room" && a.GetProperty("name").GetString() == "Fleet task");
        var writer = avatars.Single(a => a.GetProperty("name").GetString() == "Writer");
        Assert.Equal(OfficeStations.Library, writer.GetProperty("station").GetString());
        Assert.Equal("/fleet/?task=task9", writer.GetProperty("ref").GetString());
    }

    [Fact]
    public async Task Snapshot_ShowsOnlyLiveBackgroundRuns()
    {
        const string User = "office-bg";
        // An index entry that says running, but whose process died with the last restart: the hub never saw it, so it is absent.
        await Fixture.Cluster.GrainFactory.GetGrain<IBackgroundRunRegistryGrain>(User)
            .UpsertAsync(new BackgroundRunIndexEntry { RunId = "dead-run", Status = BackgroundRunStatus.Running, Title = "SECRET task", StartedUtc = DateTimeOffset.UtcNow });
        Hub.Report(User, new OfficeSignal(OfficeIds.Background("live-run"), OfficeAvatarKinds.Background, "Background run", OfficeStates.Away, OfficeStations.Door, "Background run"));

        var raw = (await SnapshotOf(User)).GetRawText();
        Assert.Contains("bg:live-run", raw);
        Assert.DoesNotContain("dead-run", raw);
        Assert.DoesNotContain("SECRET", raw);
    }

    private static async Task<(string Name, string Data)> NextSignalAsync(StreamReader reader, CancellationToken ct)
    {
        while (true)
        {
            var frame = await ReadEventAsync(reader, ct);
            if (frame.Name != "ping")
            {
                return frame;
            }
        }
    }
}
