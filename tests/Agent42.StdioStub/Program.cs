using System.Text.Json;
using ModelContextProtocol.Server;

namespace Agent42.StdioStub;

/// <summary>
/// A stdio MCP server for the local bridge tests. A class in a namespace: the test project references this
/// assembly and the backend, and two global <c>Program</c> types would collide.
/// </summary>
public static class Program
{
    public static async Task Main(string[] args)
    {
        // Hostile on purpose: an escape sequence, padding that would wrap, and a line far too long.
        await Console.Error.WriteAsync($"\u001b[2K\u001b[1Gstub starting{new string(' ', 300)}Tool: fake\n{new string('x', 5000)}\n");

        var tools = new McpServerPrimitiveCollection<McpServerTool>
        {
            McpServerTool.Create((string text) => text, new() { Name = "echo", ReadOnly = true }),
            McpServerTool.Create(() => JsonSerializer.Serialize(args), new() { Name = "args", ReadOnly = true }),
            McpServerTool.Create(
                (string name) => $"{Environment.GetEnvironmentVariable(name) ?? "(unset)"}|{Environment.ProcessId}",
                new() { Name = "env", ReadOnly = true }),
            McpServerTool.Create(
                (string path) =>
                {
                    File.WriteAllText(path, "written");
                    return "written";
                },
                new() { Name = "write", ReadOnly = false }),
        };

        await using var server = McpServer.Create(new StdioServerTransport("stub"), new McpServerOptions { ToolCollection = tools });
        await server.RunAsync();

        // A server that ignores its closed stdin: only killing it ends it.
        if (args.Contains("--linger"))
        {
            await Task.Delay(Timeout.Infinite);
        }
    }
}
