using Agent42.Agents;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Server;

namespace Agent42.Backend;

/// <summary>
/// Decides which tools each MCP prefix lists (plan-canvas S0/S6). The Backend runs ONE MCP server
/// (<see cref="AgentMcpServerRegistration.AddAgentMcpServer"/>): a second <c>AddMcpServer()</c> was measured to leak every tool
/// onto every prefix, so both tool types are registered once and the collection is narrowed per request.
///
/// <para><b>A three-way decision that never fails open</b>: a path under the canvas prefix keeps only the canvas tools, one under the
/// agent prefix keeps only the agent tools, and any other path keeps none. Tools are matched against EXPLICIT name sets, so a new
/// tool that nobody added to a set is listed nowhere, rather than everywhere.</para>
/// </summary>
public static class McpSurfaceScope
{
    private static readonly HashSet<string> AgentTools = new(StringComparer.Ordinal) { "ask_agent" };

    private static readonly HashSet<string> CanvasTools = new(StringComparer.Ordinal)
    {
        CanvasToolDescriptions.ListName,
        CanvasToolDescriptions.GetName,
        CanvasToolDescriptions.CreateName,
        CanvasToolDescriptions.AddWidgetName,
        CanvasToolDescriptions.UpdateWidgetName,
        CanvasToolDescriptions.RemoveWidgetName,
        CanvasToolDescriptions.AppendWidgetName,
        CanvasToolDescriptions.GetAnswerName,
        CanvasToolDescriptions.SetWidgetExpiryName,
        CanvasToolDescriptions.SetWidgetTagsName,
        CanvasToolDescriptions.RetireActorName,
        LogbookReport.ToolName,
    };

    /// <summary>The tool names a request path may see; empty for a path that is neither MCP prefix.</summary>
    public static IReadOnlySet<string> AllowedFor(PathString path)
        => path.StartsWithSegments(CanvasMcpLimits.RoutePrefix) ? CanvasTools
            : path.StartsWithSegments(AgentMcpLimits.RoutePrefix) ? AgentTools
            : new HashSet<string>();

    /// <summary>The transport's <c>ConfigureSessionOptions</c> hook: removes every tool the request's prefix may not see.</summary>
    internal static Task NarrowAsync(HttpContext context, ModelContextProtocol.Server.McpServerOptions options, CancellationToken cancellationToken)
    {
        // Instructions are set on EVERY call, null off the canvas prefix, so a value can never carry over from another prefix
        // (ADR 0166 amendment: agent guide). The hook runs per request on the stateless transport.
        options.ServerInstructions = context.Request.Path.StartsWithSegments(CanvasMcpLimits.RoutePrefix) ? CanvasAgentGuide.McpInstructions : null;
        var allowed = AllowedFor(context.Request.Path);
        var tools = options.ToolCollection;
        if (tools is null)
        {
            return Task.CompletedTask;
        }

        foreach (var tool in tools.ToList().Where(t => !allowed.Contains(t.ProtocolTool.Name)))
        {
            tools.Remove(tool);
        }

        return Task.CompletedTask;
    }
}
