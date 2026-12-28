using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// The Canvas half of the MCP wiring (plan-canvas S6): the key gate and the map for <c>/api/canvas-mcp</c>.
///
/// <para><b>There is no <c>AddCanvasMcpServer</c> on purpose.</b> The Backend runs ONE MCP server, and
/// <see cref="AgentMcpServerRegistration.AddAgentMcpServer"/> is its single <c>AddMcpServer()</c> call: a second call was measured
/// (S0) to leak every tool onto every prefix. That registration also adds <see cref="CanvasMcpTools"/>, and
/// <see cref="McpSurfaceScope"/> lists them only under <see cref="CanvasMcpLimits.RoutePrefix"/>. The tools resolve
/// <see cref="CanvasService"/> lazily, so a host that maps only the agent MCP carries no canvas dependency; a host that maps this
/// one also needs <see cref="CanvasRegistration.AddCanvasService"/> and a canvas blob port.</para>
///
/// <para>Same two-member split as the agent surface, for the same reason: the gate half must be installable and executable by a
/// test, and it must sit <b>above</b> <c>UseDefaultFiles</c>/<c>UseStaticFiles</c>.</para>
/// </summary>
public static class CanvasMcpServerRegistration
{
    /// <summary>Installs the canvas key gate over everything under <see cref="CanvasMcpLimits.RoutePrefix"/> (segment-safe, case-insensitive).</summary>
    public static void UseCanvasMcpKeyGate(this IApplicationBuilder app)
        => app.UseWhen(
            http => http.Request.Path.StartsWithSegments(CanvasMcpLimits.RoutePrefix),
            gated => gated.Use(CanvasMcpKeyGate.InvokeAsync));

    /// <summary>
    /// Maps the JSON-RPC surface: one endpoint answering the bare prefix and its trailing-slash form (as measured for
    /// <see cref="AgentMcpServerRegistration.MapAgentMcpServer"/>), so both need an <c>excludedPaths</c> entry.
    /// </summary>
    public static void MapCanvasMcpServer(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapMcp(CanvasMcpLimits.RoutePrefix);
        // Same key, same gate, not an MCP tool: a client's hook reports presence whether or not its model calls anything (ADR 0184).
        endpoints.MapPost(OfficePresenceEndpoint.Route, OfficePresenceEndpoint.HandleAsync);
    }
}
