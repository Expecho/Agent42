using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.AI;

namespace Agent42.DevHost;

/// <summary>
/// Offline stand-in for <see cref="IMcpConnectionFactory"/>: hands back a couple of canned tools instead of
/// dialling a real MCP server, so the ADR 0064 Test button has something to report offline.
///
/// <para>The endpoint whose id is <c>https://cold.invalid/mcp</c> (the seeded never-connected server) THROWS,
/// so the failure leg — a curated reason, no exception text — is exercisable too.</para>
/// </summary>
internal sealed class OfflineMcpConnectionFactory : IMcpConnectionFactory
{
    public Task<McpServerConnection> ConnectAsync(
        StoredMcpServer server, McpConnectionSecrets secrets, CancellationToken cancellationToken)
    {
        if (server.Endpoint.Contains("cold.invalid", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("offline: simulated unreachable MCP server");
        }

        IReadOnlyList<AITool> tools =
        [
            AIFunctionFactory.Create(() => "ok", "demo_search", "a demo MCP search tool"),
            AIFunctionFactory.Create(() => "ok", "demo_delete", "a demo MCP delete tool"),
        ];
        return Task.FromResult(new McpServerConnection(tools, new NoopAsyncDisposable()));
    }

    private sealed class NoopAsyncDisposable : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
