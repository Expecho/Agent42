namespace Agent42.Backend;

/// <summary>What an office avatar is (ADR 0173). A closed set: the page maps each to an art class.</summary>
public static class OfficeAvatarKinds
{
    /// <summary>A stored chat agent (the user's own persona).</summary>
    public const string Stored = "stored";

    /// <summary>An agent of a running fleet task.</summary>
    public const string Fleet = "fleet";

    /// <summary>A canvas (external) agent.</summary>
    public const string Canvas = "canvas";

    /// <summary>
    /// A display-only sub-actor under a canvas agent's key (ADR 0173 amendment): hub-only like a fleet avatar, always carries a
    /// <see cref="OfficeSignal.Parent"/>, and goes when idle, retired, or when its parent is gone.
    /// </summary>
    public const string CanvasActor = "canvas-actor";

    /// <summary>A plain chat. Reserved: plain chats get no avatar in v1, so nothing reports it.</summary>
    public const string Chat = "chat";

    /// <summary>A background run: its own avatar, never the stored agent's.</summary>
    public const string Background = "background";

    /// <summary>
    /// One session of an outside AI client, reported by its presence hook (ADR 0184): hub-only, always under the canvas agent whose key
    /// reports it (<see cref="OfficeSignal.Parent"/>), with its subagents as a count, and gone when silent.
    /// </summary>
    public const string Session = "session";

    /// <summary>
    /// Work that came through a channel and has no stored agent (ADR 0184): a chat app, reminders, mail or agent-run. Hub-only, and
    /// gone a while after it settles.
    /// </summary>
    public const string Channel = "channel";

    /// <summary>A fleet team room (not an avatar: a place that agents sit in).</summary>
    public const string Room = "room";
}

/// <summary>What an avatar is doing. Computed on the server so the mapping is unit-tested in C#.</summary>
public static class OfficeStates
{
    public const string Idle = "idle";
    public const string Working = "working";
    public const string Thinking = "thinking";
    public const string Reviewing = "reviewing";
    public const string Waiting = "waiting";
    public const string Away = "away";
    public const string Done = "done";
    public const string Alert = "alert";
}

/// <summary>The events an outside client's presence hook may report (ADR 0184): a closed set, carried on a session signal only.</summary>
public static class OfficePresenceEvents
{
    public const string SessionStart = "session_start";
    public const string SessionEnd = "session_end";
    public const string Prompt = "prompt";
    public const string ToolStart = "tool_start";
    public const string ToolEnd = "tool_end";
    public const string Waiting = "waiting";
    public const string SubagentStart = "subagent_start";
    public const string SubagentStop = "subagent_stop";
    public const string TurnEnd = "turn_end";
    public const string TurnFailed = "turn_failed";
    public const string Compact = "compact";
}

/// <summary>Where an avatar walks to. The page owns the geometry; the server only names the place.</summary>
public static class OfficeStations
{
    public const string Desk = "desk";
    public const string Library = "library";
    public const string Cabinets = "cabinets";
    public const string Studio = "studio";
    public const string Whiteboard = "whiteboard";
    public const string Phone = "phone";
    public const string ReviewTable = "review";
    public const string UserDesk = "user";
    public const string Door = "door";
    public const string TeamRoom = "room";
    public const string Meeting = "meeting";
}

/// <summary>
/// The presence contract: one avatar's current state, as the producers report it and as the stream and snapshot carry it.
///
/// <para><b>No content ever travels here</b> (ADR 0013/0173): <see cref="Label"/> is built only from agent names, tool names, fleet
/// event types, canvas titles and fixed words, never from a prompt, a tool argument or result, or a task text. The mapper tests pin it.</para>
/// </summary>
/// <param name="AvatarId">Stable id: <c>agent:{id}</c>, <c>canvas:{id}</c>, <c>canvas-actor:{agentId}:{actor}</c>, <c>bg:{runId}</c>, <c>fleet:{taskId}:{agentId}</c>, <c>room:{teamId}</c>.</param>
/// <param name="AvatarKind">One of <see cref="OfficeAvatarKinds"/>.</param>
/// <param name="Name">The display name (an agent or team name the user or planner chose).</param>
/// <param name="State">One of <see cref="OfficeStates"/>.</param>
/// <param name="Station">One of <see cref="OfficeStations"/>.</param>
/// <param name="Label">A short metadata-only caption, or null.</param>
/// <param name="Ref">A same-origin deep link built from ids, or null.</param>
/// <param name="Seq">Assigned by the hub per user; 0 on a signal not yet reported.</param>
/// <param name="TurnId">Set by chat signals: the turn this signal belongs to (the refcount rule: one avatar, several turns).</param>
/// <param name="TurnEnd">With <see cref="TurnId"/>: this turn is over, drop it from the avatar's active set.</param>
/// <param name="Group">Fleet task id (or null): everything of one task shares it, and <see cref="EndsGroup"/> evicts it.</param>
/// <param name="EndsGroup">With <see cref="Group"/>: the task finished, evict every avatar of the group after this signal.</param>
/// <param name="ParentRoom">For a <see cref="OfficeAvatarKinds.Room"/>: the parent team's room id; for a fleet avatar: its room id.</param>
/// <param name="Parent">For a <see cref="OfficeAvatarKinds.CanvasActor"/> or <see cref="OfficeAvatarKinds.Session"/>: the avatar id of the canvas agent whose key it writes under.</param>
/// <param name="Since">Stamped by the hub: when the avatar entered the state it shows. In-process only; a producer's value is overwritten.</param>
/// <param name="Client">For a session: which AI client reports it, from a closed set.</param>
/// <param name="Child">For a session: the subagent the event came from, or null for the main loop.</param>
/// <param name="ClientAt">For a session: the client's time of the event in unix milliseconds, used to drop late events.</param>
/// <param name="Children">Stamped by the hub: how many subagents of a session are running.</param>
/// <param name="Event">For a session: one of <see cref="OfficePresenceEvents"/>, which the hub's session rules switch on.</param>
public sealed record OfficeSignal(
    string AvatarId,
    string AvatarKind,
    string Name,
    string State,
    string Station,
    string? Label = null,
    string? Ref = null,
    long Seq = 0,
    string? TurnId = null,
    bool TurnEnd = false,
    string? Group = null,
    bool EndsGroup = false,
    string? ParentRoom = null,
    string? Parent = null,
    DateTimeOffset? Since = null,
    string? Client = null,
    string? Child = null,
    long? ClientAt = null,
    int Children = 0,
    string? Event = null);

/// <summary>The hub's and the roster's caps and retention. The defaults are the production values; a test passes smaller ones.</summary>
public sealed record OfficeHubOptions(
    int SubscribersPerUser = 4,
    int SubscribersGlobal = 200,
    int QueueDepth = 256,
    int MaxAvatarsPerUser = 200,
    TimeSpan? DoneRetention = null,
    TimeSpan? AlertRetention = null,
    TimeSpan? PingInterval = null,
    int MaxActorsPerAgent = 8,
    TimeSpan? ActorIdleRetention = null,
    int MaxSessionsPerAgent = 16)
{
    /// <summary>How long a canvas sub-actor avatar stays without a signal before the hub drops it (ADR 0173 amendment).</summary>
    public TimeSpan ActorIdleFor => ActorIdleRetention ?? TimeSpan.FromMinutes(10);

    /// <summary>How long a finished fleet avatar stays in the snapshot (its fade).</summary>
    public TimeSpan DoneFor => DoneRetention ?? TimeSpan.FromSeconds(15);

    /// <summary>How long an alert stays up when no new turn starts.</summary>
    public TimeSpan AlertFor => AlertRetention ?? TimeSpan.FromMinutes(10);

    /// <summary>The named <c>ping</c> event's period (EventSource never exposes comment lines, so the client watchdog needs a named one).</summary>
    public TimeSpan Ping => PingInterval ?? TimeSpan.FromSeconds(15);
}
