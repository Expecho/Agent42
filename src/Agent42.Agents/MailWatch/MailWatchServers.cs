using Microsoft.Extensions.AI;

namespace Agent42.Agents;

/// <summary>
/// Which MCP servers a mail watch can use (ADR 0162). "Gmail-shaped" is judged by tool names only: the server exposes
/// both <c>read_thread</c> and <c>search_email</c>. Another mail server with the same names would work, untested.
/// </summary>
public static class MailWatchServers
{
    public static bool IsGmailShaped(McpServerTools server)
        => MailWatchLimits.RequiredServerTools.All(name =>
            server.Tools.Any(t => t is AIFunction && string.Equals(t.Name, name, StringComparison.Ordinal)));

    /// <summary>The tool of <paramref name="server"/> named <paramref name="name"/>, or null.</summary>
    public static AIFunction? Tool(McpServerTools server, string name)
        => server.Tools.OfType<AIFunction>().FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal));

    /// <summary>A <see cref="McpToolInvoker"/> over one server's tools: a missing tool is a failure, not a silent no-op.</summary>
    public static McpToolInvoker InvokerFor(McpServerTools server)
        => async (name, arguments, ct) =>
        {
            var tool = Tool(server, name)
                ?? throw new InvalidOperationException($"The mail server has no '{name}' tool.");
            return await tool.InvokeAsync(new AIFunctionArguments(arguments.ToDictionary(kv => kv.Key, kv => kv.Value)), ct);
        };
}
