using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// The credential rule for the Canvas MCP surface at <c>/api/canvas-mcp</c> (plan-canvas S6), and the middleware that enforces it.
/// The shape is <see cref="AgentMcpKeyGate"/>: prefix middleware above static files (the surface is on <c>excludedPaths</c>, so
/// there is no Easy Auth principal to fall back on), one uniform 401, the caller published on <see cref="HttpContext.Items"/>.
///
/// <para><b>Its own credential namespace.</b> The key resolves through <see cref="ICanvasKeyDirectoryGrain"/> (a directory of its
/// own, keyed by the same <see cref="ApiKey.Hash"/>), never <see cref="IAgentKeyDirectoryGrain"/>, so a stored-agent key gets a 401
/// here and a canvas key gets a 401 on <c>/api/agent-mcp</c> and <c>/api/agent-run</c>. The owner id comes from the directory
/// entry and never from <c>GetUserId()</c>.</para>
///
/// <para><b>Failures are uniform</b>: a missing key, an unknown or regenerated-away key and a deleted agent answer with one body.</para>
/// </summary>
public static class CanvasMcpKeyGate
{
    /// <summary>The key under which the gate publishes the resolved caller for the tool methods.</summary>
    public const string CallerItemKey = "agent42.canvasmcp.caller";

    /// <summary>The single body every rejection returns. It says nothing about which check failed.</summary>
    public const string RejectionBody = "Missing or invalid X-Api-Key.";

    /// <summary>Resolves a raw key to its canvas agent, or <c>null</c>. Fails closed at every step.</summary>
    public static async Task<CanvasMcpCaller?> ResolveAsync(string? apiKey, IGrainFactory grains)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return null;
        }

        var owner = await grains.GetGrain<ICanvasKeyDirectoryGrain>(ApiKey.Hash(apiKey)).ResolveAsync();
        if (owner is null)
        {
            return null;
        }

        var agent = await grains.GetGrain<ICanvasAgentRegistryGrain>(owner.UserId).GetAsync(owner.AgentId);
        return agent is null ? null : new CanvasMcpCaller(owner.UserId, agent);
    }

    /// <summary>Rejects an unauthenticated request with 401 before the protocol is reached; otherwise stashes the caller.</summary>
    public static async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        var grains = context.RequestServices.GetRequiredService<IGrainFactory>();
        var caller = await ResolveAsync(context.Request.Headers["X-Api-Key"].ToString(), grains);
        // A presence hook calls on every tool use, so only its refusals are worth a line.
        if (caller is null || !context.Request.Path.StartsWithSegments(OfficePresenceEndpoint.Route))
        {
            McpClientLog.Log(context, "canvas", caller?.Agent.Id);
        }

        if (caller is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "text/plain";
            await context.Response.WriteAsync(RejectionBody, cancellationToken: CancellationToken.None);
            return;
        }

        // The connection's default actor label (ADR 0166 amendment): kept raw here and normalised by the tool, so a bad header is an in-band
        // refusal on the tool that wrote, never a 401 that hides a working key.
        context.Items[CallerItemKey] = caller with { ActorHeader = context.Request.Headers[CanvasActors.HeaderName].ToString() };
        await next(context);
    }
}

/// <summary>An authenticated Canvas MCP caller: the owning user and the canvas agent their key authenticates. Never crosses a grain.</summary>
public sealed record CanvasMcpCaller(string UserId, CanvasAgent Agent, string? ActorHeader = null)
{
    /// <summary>The author every write by this caller carries: the key's agent, never an argument. No actor.</summary>
    public CanvasAuthor Author => new(Agent.Id, Agent.Name, CanvasAuthorKind.Agent);

    /// <summary>
    /// The author with its display-only sub-actor: the per-call argument when given, else the <c>X-Canvas-Actor</c> header, else none. The
    /// id stays the key's agent, so no access, ownership or rate-limit decision can see the actor. <c>null</c> with a refusal for a bad label.
    /// </summary>
    public CanvasAuthor? AuthorFor(string? actor, out string? refusal)
    {
        var label = CanvasActors.Normalize(string.IsNullOrWhiteSpace(actor) ? ActorHeader : actor, out refusal);
        return label is null ? null : Author with { Actor = label.Length == 0 ? null : label };
    }
}
