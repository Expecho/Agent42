namespace Agent42.Agents;

/// <summary>Constants of the Canvas MCP surface (plan-canvas S6), the mirror of <see cref="AgentMcpLimits"/>.</summary>
public static class CanvasMcpLimits
{
    /// <summary>
    /// The route the Canvas MCP surface is served under. Also the prefix <c>CanvasMcpKeyGate</c> covers and the stem of both
    /// <c>excludedPaths</c> entries (bare and <c>/*</c>, the same measured reason as <see cref="AgentMcpLimits.RoutePrefix"/>).
    /// </summary>
    public const string RoutePrefix = "/api/canvas-mcp";
}
