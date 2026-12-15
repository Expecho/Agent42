using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agent42.Backend;

/// <summary>
/// Logs which client talks to an MCP surface (<c>/api/agent-mcp</c>, <c>/api/canvas-mcp</c>). Called from both key gates, so
/// every request is covered, accepted or rejected.
///
/// <para><b>Why the User-Agent and not <c>clientInfo</c>.</b> The transport is stateless (see
/// <see cref="AgentMcpServerRegistration.AddAgentMcpServer"/>): <c>clientInfo</c> travels only in the <c>initialize</c> POST, and a
/// later <c>tools/call</c> is a separate request that does not repeat it. The User-Agent and the <c>MCP-Protocol-Version</c> header
/// ride on every request, so they identify the client without buffering and parsing the JSON-RPC body.</para>
///
/// <para>Both values are caller-controlled: they are truncated and stripped of control characters before they reach a log line
/// (no log forging), and they identify a client for diagnostics only, never for authorization. The API key is never logged.</para>
/// </summary>
internal static class McpClientLog
{
    private const int MaxLength = 200;

    /// <summary>Logs one request to <paramref name="surface"/>; <paramref name="caller"/> is the agent id the key resolved to, or <c>null</c> when rejected.</summary>
    public static void Log(HttpContext context, string surface, string? caller)
    {
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Agent42.McpClient");
        logger.LogInformation(
            "MCP {Surface} {Method} client={UserAgent} protocol={Protocol} agent={Agent} accepted={Accepted}",
            surface,
            context.Request.Method,
            Sanitize(context.Request.Headers.UserAgent.ToString()),
            Sanitize(context.Request.Headers["MCP-Protocol-Version"].ToString()),
            caller ?? "-",
            caller is not null);
    }

    /// <summary>
    /// The message filter that adds the SDK's <c>clientInfo</c> (name and version) to the log. Runs on every JSON-RPC request; it
    /// logs on <c>initialize</c> (after the SDK handled it, so the value is populated) and on any request that carries the
    /// per-request <c>_meta</c> clientInfo of the 2026-07-28 protocol revision. A <c>tools/call</c> under the older handshake
    /// has no clientInfo on a stateless server, and is covered by <see cref="Log"/> instead.
    /// </summary>
    internal static McpMessageHandler ClientInfoFilter(McpMessageHandler next)
        => async (context, cancellationToken) =>
        {
            await next(context, cancellationToken);

            if (context.JsonRpcMessage is not JsonRpcRequest request)
            {
                return;
            }

            var info = context.Server.ClientInfo;
            if (info is null && request.Method != RequestMethods.Initialize)
            {
                return;
            }

            var http = context.Services?.GetService<IHttpContextAccessor>()?.HttpContext;
            var logger = (context.Services?.GetService<ILoggerFactory>())?.CreateLogger("Agent42.McpClient");
            logger?.LogInformation(
                "MCP {Surface} {RpcMethod} clientInfo={ClientName} version={ClientVersion}",
                http?.Request.Path.ToString() ?? "-",
                request.Method,
                Sanitize(info?.Name ?? string.Empty),
                Sanitize(info?.Version ?? string.Empty));
        };

    private static string Sanitize(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "-";
        }

        var clean = new string(value.Where(c => !char.IsControl(c)).ToArray());
        return clean.Length > MaxLength ? clean[..MaxLength] : clean;
    }
}
