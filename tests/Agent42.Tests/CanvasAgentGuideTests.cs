using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>The public canvas agent guide route (ADR 0166 amendment: agent guide), on the canvas share host that maps <c>MapAgentApi</c>.</summary>
public sealed class CanvasAgentGuideRouteTests(CanvasShareApiFixture fixture) : SharedClusterTests<CanvasShareApiFixture>(fixture)
{
    [Fact]
    public async Task Get_Anonymous_ServesTheGuide_WithTheSafeHeaders()
    {
        using var response = await Fixture.Client.GetAsync(CanvasAgentGuide.Path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/markdown; charset=utf-8", response.Content.Headers.ContentType!.ToString());
        Assert.Equal("public, max-age=300", response.Headers.CacheControl!.ToString());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(CanvasAgentGuide.Content, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Head_Works_AndOtherVerbsAreRefused()
    {
        using var head = await Fixture.Client.SendAsync(new HttpRequestMessage(HttpMethod.Head, CanvasAgentGuide.Path));
        using var post = await Fixture.Client.PostAsync(CanvasAgentGuide.Path, new StringContent("x"));

        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
    }

    [Fact]
    public void Path_IsAlreadyPublic_SoNoBicepEntryIsNeeded()
    {
        Assert.True(PublicPaths.IsPublic(CanvasAgentGuide.Path));
        Assert.False(PublicPaths.IsPublic("/canvas/agent-guide.md"));
    }
}

/// <summary>The guide cannot drift from the tools and kinds the canvas exposes, and carries no secret or tenant value.</summary>
public sealed class CanvasAgentGuideContentTests
{
    [Fact]
    public void Guide_NamesEveryMcpToolAndEveryWidgetKind()
    {
        var tools = new[]
        {
            CanvasToolDescriptions.ListName, CanvasToolDescriptions.GetName, CanvasToolDescriptions.CreateName,
            CanvasToolDescriptions.AddWidgetName, CanvasToolDescriptions.UpdateWidgetName, CanvasToolDescriptions.RemoveWidgetName,
            CanvasToolDescriptions.AppendWidgetName, CanvasToolDescriptions.GetAnswerName, CanvasToolDescriptions.SetWidgetExpiryName,
            CanvasToolDescriptions.SetWidgetTagsName, CanvasToolDescriptions.RetireActorName, LogbookReport.ToolName,
        };
        var text = CanvasAgentGuide.Content;

        foreach (var tool in tools)
        {
            Assert.Contains($"`{tool}`", text, StringComparison.Ordinal);
        }

        foreach (var kind in CanvasWidgetKinds.All)
        {
            Assert.Contains($"`{CanvasWidgetKinds.Name(kind)}`", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void McpToolSet_MatchesTheNamesTheGuideIsCheckedAgainst()
        => Assert.Equal(12, McpSurfaceScope.AllowedFor("/api/canvas-mcp").Count);

    // ADR 0166 amendment (sub-actors): the guide tells an agent the header, the argument, the retire tool and that a label grants nothing.
    [Fact]
    public void Guide_ExplainsSubActors_AsALabelNotAPermission()
    {
        var text = CanvasAgentGuide.Content;

        Assert.Contains(CanvasActors.HeaderName, text, StringComparison.Ordinal);
        Assert.Contains("`actor`", text, StringComparison.Ordinal);
        Assert.Contains("a label, not a permission", text, StringComparison.Ordinal);
        Assert.Contains("at most 8 actors", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Guide_KeepsTheHostGeneric_AndHoldsNoSecret()
    {
        var text = CanvasAgentGuide.Content;

        Assert.Contains("<host>", text, StringComparison.Ordinal);
        Assert.DoesNotContain("agent42.nl", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(@"sk_canvas_[A-Za-z0-9]{8,}", text);
    }
}

/// <summary>MCP <c>instructions</c> appear on the canvas prefix only, over a real handshake, interleaved so a leak between prefixes would show.</summary>
public sealed class CanvasMcpInstructionsTests(CanvasMcpFixture fixture) : SharedClusterTests<CanvasMcpFixture>(fixture)
{
    [Fact]
    public async Task Initialize_CarriesInstructions_OnlyOnTheCanvasPath()
    {
        var user = "cmcpi-" + Guid.NewGuid().ToString("N");
        var registry = Cluster.GrainFactory.GetGrain<ICanvasAgentRegistryGrain>(user);
        var canvasKey = (await registry.MintAsync(new CanvasAgentSpec { Name = "I", AllCanvases = true })).RawKey!;
        var stored = (await (await Fixture.Client.PostAsJsonAsync("/api/agents",
                new AgentUpsertRequest("Stored instr", "", "gpt-4o", "You are stored.", McpExposed: true)))
            .Content.ReadFromJsonAsync<AgentSaveResponse>())!;
        var agentKey = stored.ApiKey!;

        var first = await InstructionsAsync(CanvasMcpLimits.RoutePrefix, canvasKey);
        var agent = await InstructionsAsync(AgentMcpLimits.RoutePrefix, agentKey);
        var second = await InstructionsAsync(CanvasMcpLimits.RoutePrefix, canvasKey);

        Assert.Equal(CanvasAgentGuide.McpInstructions, first);
        Assert.Null(agent);
        Assert.Equal(CanvasAgentGuide.McpInstructions, second);
        Assert.Contains(CanvasAgentGuide.Path, first, StringComparison.Ordinal);
        Assert.DoesNotContain("canvas_add_widget", first, StringComparison.Ordinal);
    }

    private async Task<string?> InstructionsAsync(string path, string key)
    {
        const string body = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{},\"clientInfo\":{\"name\":\"t\",\"version\":\"1\"}}}";
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        request.Headers.Add("X-Api-Key", key);
        using var response = await Fixture.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync();
        var marker = text.IndexOf("data:", StringComparison.Ordinal);
        var json = marker >= 0 ? text[(marker + 5)..].Trim() : text;
        var result = JsonDocument.Parse(json).RootElement.GetProperty("result");
        return result.TryGetProperty("instructions", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
    }
}
