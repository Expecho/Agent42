using Agent42.Agents;
using Agent42.Backend;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Agent42.Tests;

/// <summary>
/// A <see cref="SharedApiFixture"/> that stands up BOTH MCP surfaces the way Program.cs does (plan-canvas S6): one
/// <c>AddAgentMcpServer()</c>, both key gates above the mapping, both maps. Both are needed because the credential-namespace and
/// tool-disjointness tests cross the two prefixes. Shaped on <see cref="AgentMcpFixture"/>, plus the canvas service and an
/// in-memory blob port (what DevHost registers).
/// </summary>
public sealed class CanvasMcpFixture : SharedApiFixture
{
    /// <summary>The canvas writer the host serves from, so a test can arrange state as the owner.</summary>
    public CanvasService Canvases => App.Services.GetRequiredService<CanvasService>();

    /// <summary>The presence hub the host reports to (ADR 0173), so a test can see which avatars a write or a retire produced.</summary>
    public OfficePresenceHub Hub { get; } = new();

    protected override void Configure(WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<ICanvasBlobs, InMemoryCanvasBlobs>();
        builder.Services.AddSingleton<IOfficeActivity>(Hub);
        builder.Services.AddCanvasService();
        builder.Services.AddSingleton<ILogbookWriter, LogbookWriter>();
        builder.Services.AddAgentMcpServer();
    }

    protected override void ConfigureApp(WebApplication app)
    {
        app.UseAgentMcpKeyGate();
        app.UseCanvasMcpKeyGate();
        app.MapAgentMcpServer();
        app.MapCanvasMcpServer();
    }
}
