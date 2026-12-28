using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>Avatar id and deep-link shapes. One place, so a producer and the roster can never disagree.</summary>
public static class OfficeIds
{
    public static string Agent(string agentId) => $"agent:{agentId}";

    public static string CanvasAgent(string agentId) => $"canvas:{agentId}";

    /// <summary>A sub-actor of a canvas key; the label is lower-cased so "Coder" and "coder" are one avatar.</summary>
    public static string CanvasActor(string agentId, string actor) => $"canvas-actor:{agentId}:{CanvasActors.Key(actor)}";

    /// <summary>One session of an outside client, under the canvas key that reports it (ADR 0184).</summary>
    public static string Session(string agentId, string session) => $"session:{agentId}:{session}";

    /// <summary>The avatar of work that came through a channel and has no stored agent (ADR 0184).</summary>
    public static string Channel(string source) => $"channel:{source}";

    public static string Background(string runId) => $"bg:{runId}";

    public static string FleetAgent(string taskId, string agentId) => $"fleet:{taskId}:{agentId}";

    public static string Room(string taskId, string teamId) => $"room:{taskId}:{teamId}";

    /// <summary>The chat app, for an avatar with no conversation to open (an idle one).</summary>
    public const string ChatRef = "/";

    /// <summary>One conversation (ADR 0184). The app opens it only when the id is in the user's own list.</summary>
    public static string Chat(string conversationId) => $"/?c={Uri.EscapeDataString(conversationId)}";

    public static string FleetRef(string taskId) => $"/fleet/?task={Uri.EscapeDataString(taskId)}";

    public static string CanvasRef(string canvasId, string? widgetId = null)
        => widgetId is null
            ? $"/canvas/?c={Uri.EscapeDataString(canvasId)}"
            : $"/canvas/?c={Uri.EscapeDataString(canvasId)}&w={Uri.EscapeDataString(widgetId)}";
}

/// <summary>What <c>/api/office/snapshot</c> and the stream's first frame carry: the seq to resume after, and every avatar.</summary>
public sealed record OfficeSnapshot(long Seq, IReadOnlyList<OfficeSignal> Avatars);

/// <summary>
/// Builds the snapshot: the durable roster (stored agents, canvas agents) as idle avatars, with the hub's live state laid over
/// it, plus the hub-only avatars (fleet, background, channel, session). Read-only: it reads <see cref="IAgentRegistryGrain.GetAllAsync"/> directly
/// and never goes through <c>GET /api/agents</c>, whose handler seeds the research agent (a write a view must not have), and it
/// projects to id, name and kind, never the prompt, key hash or email token.
/// </summary>
public static class OfficeRoster
{
    public static async Task<OfficeSnapshot> BuildAsync(IGrainFactory grains, OfficePresenceHub hub, string userId)
    {
        var (seq, live) = hub.Snapshot(userId);
        var avatars = new Dictionary<string, OfficeSignal>(StringComparer.Ordinal);
        foreach (var agent in await grains.GetGrain<IAgentRegistryGrain>(userId).GetAllAsync())
        {
            var id = OfficeIds.Agent(agent.Id);
            avatars[id] = Idle(id, OfficeAvatarKinds.Stored, agent.Name, OfficeIds.ChatRef);
        }

        foreach (var agent in await grains.GetGrain<ICanvasAgentRegistryGrain>(userId).ListAsync())
        {
            var id = OfficeIds.CanvasAgent(agent.Id);
            avatars[id] = Idle(id, OfficeAvatarKinds.Canvas, agent.Name, "/canvas/");
        }

        foreach (var signal in live)
        {
            if (avatars.TryGetValue(signal.AvatarId, out var rostered))
            {
                avatars[signal.AvatarId] = signal with { Name = rostered.Name };
            }
            else if (signal.AvatarKind is OfficeAvatarKinds.CanvasActor or OfficeAvatarKinds.Session)
            {
                // A sub-actor or client session lives only under a canvas agent the registry still has; one without a parent never appears.
                if (signal.Parent is { } parent && avatars.TryGetValue(parent, out var owner) && owner.AvatarKind == OfficeAvatarKinds.Canvas)
                {
                    avatars[signal.AvatarId] = signal;
                }
            }
            else if (signal.AvatarKind is not (OfficeAvatarKinds.Stored or OfficeAvatarKinds.Canvas))
            {
                // A deleted stored or canvas agent does not linger; fleet, room and background avatars exist only in the hub.
                avatars[signal.AvatarId] = signal;
            }
        }

        return new OfficeSnapshot(seq, [.. avatars.Values]);
    }

    private static OfficeSignal Idle(string id, string kind, string name, string link)
        => new(id, kind, name, OfficeStates.Idle, OfficeStations.Desk, Ref: link);
}
