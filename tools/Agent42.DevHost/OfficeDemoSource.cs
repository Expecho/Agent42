using Agent42.Agents;
using Agent42.Backend;

namespace Agent42.DevHost;

/// <summary>
/// A scripted presence loop for <c>local-dev</c>, registered only when <c>Office:DemoFeed=true</c> (ADR 0173): it seeds two stored agents and
/// one canvas agent, then plays a signal for every row of the state-to-behaviour table, forever. DevHost has no real activity to show, so
/// this is what the page and <c>office.spec.mjs</c> run against. <c>Office:DemoStepMs</c> sets the pace (default 1500).
/// </summary>
public sealed class OfficeDemoSource(IOfficeActivity office, IGrainFactory grains, IConfiguration configuration, ILogger<OfficeDemoSource> logger)
    : BackgroundService
{
    private const string User = "local-dev";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var step = TimeSpan.FromMilliseconds(configuration.GetValue("Office:DemoStepMs", 1500));
        try
        {
            var (scribe, researcher, plotter) = await SeedAsync();
            while (!stoppingToken.IsCancellationRequested)
            {
                foreach (var signals in Script(scribe, researcher, plotter))
                {
                    foreach (var signal in signals)
                    {
                        office.Report(User, signal);
                    }

                    await Task.Delay(step, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The office demo feed stopped.");
        }
    }

    private async Task<(string Scribe, string Researcher, string Plotter)> SeedAsync()
    {
        var registry = grains.GetGrain<IAgentRegistryGrain>(User);
        var scribe = (await registry.SaveAsync(new AgentDefinition("", "Scribe", "", "demo", "You write.", default, default))).Agent.Id;
        var researcher = (await registry.SaveAsync(new AgentDefinition("", "Researcher", "", "demo", "You research.", default, default))).Agent.Id;
        var plotter = (await grains.GetGrain<ICanvasAgentRegistryGrain>(User).MintAsync(new CanvasAgentSpec { Name = "Plotter", AllCanvases = true })).Agent!.Id;
        return (OfficeIds.Agent(scribe), OfficeIds.Agent(researcher), OfficeIds.CanvasAgent(plotter));
    }

    private static OfficeSignal S(string id, string kind, string name, string state, string station, string? label = null, string? link = null,
        string? turn = null, string? group = null, string? room = null)
        => new(id, kind, name, state, station, label, link, TurnId: turn, Group: group, ParentRoom: room);

    /// <summary>A canvas sub-actor under the demo plotter (ADR 0173 amendment): hub-only, with its parent, so the snapshot keeps it while the plotter is rostered.</summary>
    private static OfficeSignal Actor(string plotter, string name, string state, string station, string? label = null)
        => new(OfficeIds.CanvasActor(plotter["canvas:".Length..], name), OfficeAvatarKinds.CanvasActor, "Plotter / " + name, state, station, label,
            OfficeIds.CanvasRef("demo"), Parent: plotter);

    /// <summary>One report of a demo client session under the plotter's key (ADR 0184), shaped like the presence route's.</summary>
    private static OfficeSignal Session(string plotter, string session, string repo, string presenceEvent, string state, string station,
        string? label = null, string? child = null)
        => new(OfficeIds.Session(plotter["canvas:".Length..], session), OfficeAvatarKinds.Session, repo, state, station, label, "/canvas/",
            Parent: plotter, Client: "claude-code", Child: child, ClientAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Event: presenceEvent);

    private static OfficeSignal TurnEnds(OfficeSignal signal) => signal with { TurnEnd = true };

    private static OfficeSignal GroupEnds(OfficeSignal signal) => signal with { EndsGroup = true };

    private static IEnumerable<OfficeSignal[]> Script(string scribe, string researcher, string plotter)
    {
        const string Task = "demo-task";
        var root = OfficeIds.Room(Task, "root");
        var sub = OfficeIds.Room(Task, "sub");
        var planner = OfficeIds.FleetAgent(Task, "planner");
        var writer = OfficeIds.FleetAgent(Task, "writer");
        var critic = OfficeIds.FleetAgent(Task, "critic");
        var fleetRef = OfficeIds.FleetRef(Task);
        const string Stored = OfficeAvatarKinds.Stored;
        const string Fleet = OfficeAvatarKinds.Fleet;
        const string Room = OfficeAvatarKinds.Room;

        // The canvas question is open from the first frame, so a viewer (and the e2e) always finds a waiting avatar quickly.
        yield return [S(plotter, OfficeAvatarKinds.Canvas, "Plotter", OfficeStates.Waiting, OfficeStations.UserDesk, "Waiting for you", OfficeIds.CanvasRef("demo", "q1"))];
        // Two client sessions under the plotter's key: one busy with two subagents, one asking for permission.
        yield return
        [
            Session(plotter, "demo-one", "agent42", OfficePresenceEvents.Prompt, OfficeStates.Thinking, OfficeStations.Desk),
            Session(plotter, "demo-one", "agent42", OfficePresenceEvents.SubagentStart, OfficeStates.Thinking, OfficeStations.Desk, child: "a1"),
            Session(plotter, "demo-one", "agent42", OfficePresenceEvents.SubagentStart, OfficeStates.Thinking, OfficeStations.Desk, child: "a2"),
            Session(plotter, "demo-two", "website", OfficePresenceEvents.Waiting, OfficeStates.Waiting, OfficeStations.UserDesk, "Needs permission"),
        ];
        yield return [S(scribe, Stored, "Scribe", OfficeStates.Working, OfficeStations.Library, "Web search", OfficeIds.ChatRef, "t1")];
        yield return [S(scribe, Stored, "Scribe", OfficeStates.Thinking, OfficeStations.Desk, "Writing", OfficeIds.ChatRef, "t1")];
        yield return [S(researcher, Stored, "Researcher", OfficeStates.Working, OfficeStations.Cabinets, "Search documents", OfficeIds.ChatRef, "t2")];
        yield return [S(researcher, Stored, "Researcher", OfficeStates.Working, OfficeStations.Studio, "Generate image", OfficeIds.ChatRef, "t2")];
        yield return [S(researcher, Stored, "Researcher", OfficeStates.Working, OfficeStations.Phone, "Calendar", OfficeIds.ChatRef, "t2")];
        yield return [TurnEnds(S(scribe, Stored, "Scribe", OfficeStates.Idle, OfficeStations.Desk, null, OfficeIds.ChatRef, "t1"))];
        yield return [TurnEnds(S(researcher, Stored, "Researcher", OfficeStates.Alert, OfficeStations.Desk, "Failed", OfficeIds.ChatRef, "t2"))];
        yield return [S(OfficeIds.Background("demo-run"), OfficeAvatarKinds.Background, "Background run", OfficeStates.Away, OfficeStations.Door, "Background run", OfficeIds.ChatRef)];
        yield return [S(root, Room, "Fleet task", OfficeStates.Working, OfficeStations.TeamRoom, "Fleet task", fleetRef, group: Task)];
        yield return [S(planner, Fleet, "Planner", OfficeStates.Working, OfficeStations.TeamRoom, "Planner", fleetRef, group: Task, room: root)];
        yield return [S(sub, Room, "Research team", OfficeStates.Working, OfficeStations.TeamRoom, "Research team", fleetRef, group: Task, room: root)];
        yield return
        [
            S(writer, Fleet, "Writer", OfficeStates.Working, OfficeStations.TeamRoom, "Writer", fleetRef, group: Task, room: sub),
            S(critic, Fleet, "Critic", OfficeStates.Working, OfficeStations.TeamRoom, "Critic", fleetRef, group: Task, room: sub),
        ];
        yield return [S(writer, Fleet, "Writer", OfficeStates.Working, OfficeStations.Library, "web_search", fleetRef, group: Task, room: sub)];
        yield return [S(critic, Fleet, "Critic", OfficeStates.Reviewing, OfficeStations.ReviewTable, "Reviewing", fleetRef, group: Task, room: sub)];
        yield return [S(planner, Fleet, "Planner", OfficeStates.Waiting, OfficeStations.UserDesk, "Waiting for you", fleetRef, group: Task, room: root)];
        yield return [S(planner, Fleet, "Planner", OfficeStates.Working, OfficeStations.TeamRoom, "Planner", fleetRef, group: Task, room: root)];
        yield return [S(writer, Fleet, "Writer", OfficeStates.Done, OfficeStations.TeamRoom, null, fleetRef, group: Task, room: sub)];
        yield return [S(critic, Fleet, "Critic", OfficeStates.Alert, OfficeStations.TeamRoom, "Failed", fleetRef, group: Task, room: sub)];
        yield return [GroupEnds(S(root, Room, "Fleet task", OfficeStates.Done, OfficeStations.TeamRoom, "completed", fleetRef, group: Task))];
        yield return [S(OfficeIds.Background("demo-run"), OfficeAvatarKinds.Background, "Background run", OfficeStates.Idle, OfficeStations.Desk, "completed", OfficeIds.ChatRef)];
        yield return [S(plotter, OfficeAvatarKinds.Canvas, "Plotter", OfficeStates.Working, OfficeStations.Whiteboard, "Sales · chart", OfficeIds.CanvasRef("demo", "w1"))];
        yield return [S(plotter, OfficeAvatarKinds.Canvas, "Plotter", OfficeStates.Idle, OfficeStations.Desk, null, OfficeIds.CanvasRef("demo"))];
        yield return [Actor(plotter, "reviewer", OfficeStates.Working, OfficeStations.Whiteboard, "markdown"), Actor(plotter, "tests", OfficeStates.Working, OfficeStations.Whiteboard, "log")];
        yield return [Actor(plotter, "tests", OfficeStates.Idle, OfficeStations.Desk)];
        yield return [Actor(plotter, "reviewer", OfficeStates.Done, OfficeStations.Desk)];
        yield return [S(plotter, OfficeAvatarKinds.Canvas, "Plotter", OfficeStates.Waiting, OfficeStations.UserDesk, "Waiting for you", OfficeIds.CanvasRef("demo", "q2"))];
        yield return [Session(plotter, "demo-one", "agent42", OfficePresenceEvents.ToolStart, OfficeStates.Working, OfficeStations.Cabinets, "Read")];
        yield return [Session(plotter, "demo-two", "website", OfficePresenceEvents.ToolEnd, OfficeStates.Thinking, OfficeStations.Desk)];
        for (var i = 0; i < 4; i++)
        {
            yield return [];
        }
    }
}
