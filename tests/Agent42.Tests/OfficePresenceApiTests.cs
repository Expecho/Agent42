using System.Net;
using System.Net.Http.Json;
using System.Text;
using Agent42.Agents;
using Agent42.Backend;

namespace Agent42.Tests;

/// <summary><c>POST /api/canvas-mcp/presence</c> (ADR 0184): who may report, what is accepted, and whose office it lands in.</summary>
public sealed class OfficePresenceApiTests(CanvasMcpFixture fixture) : SharedClusterTests<CanvasMcpFixture>(fixture)
{
    private async Task<(string User, string Key, CanvasAgent Agent)> SeedAsync()
    {
        var user = $"presence-{Guid.NewGuid():N}";
        var minted = await Fixture.Cluster.GrainFactory.GetGrain<ICanvasAgentRegistryGrain>(user)
            .MintAsync(new CanvasAgentSpec { Name = "Claude", AllCanvases = true });
        return (user, minted.RawKey!, minted.Agent!);
    }

    private async Task<HttpStatusCode> PostAsync(string? key, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, OfficePresenceEndpoint.Route)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (key is not null)
        {
            request.Headers.Add("X-Api-Key", key);
        }

        using var response = await Fixture.Client.SendAsync(request);
        return response.StatusCode;
    }

    private const string Prompt = """{"event":"prompt","session":"abcdef12","client":"claude-code","repo":"agent42","at":1}""";

    [Fact]
    public async Task ACanvasKey_Reports_IntoItsOwnersOfficeOnly()
    {
        var mine = await SeedAsync();
        var other = await SeedAsync();

        Assert.Equal(HttpStatusCode.NoContent, await PostAsync(mine.Key, Prompt));

        var avatar = Assert.Single(Fixture.Hub.Snapshot(mine.User).Avatars);
        Assert.Equal(OfficeIds.Session(mine.Agent.Id, "abcdef12"), avatar.AvatarId);
        Assert.Equal("agent42", avatar.Name);
        Assert.Empty(Fixture.Hub.Snapshot(other.User).Avatars);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("sk_canvas_nonsense")]
    public async Task WithoutACanvasKey_ItIs401(string? key)
        => Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync(key, Prompt));

    [Fact]
    public async Task AStoredAgentKey_Is401()
    {
        using var created = await Fixture.Client.PostAsJsonAsync("/api/agents",
            new AgentUpsertRequest("Presence stored", "", "gpt-4o", "You are stored.", McpExposed: true));
        var key = (await created.Content.ReadFromJsonAsync<AgentSaveResponse>())!.ApiKey!;

        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync(key, Prompt));
    }

    [Theory]
    [InlineData("""{"event":"nope","session":"abcdef12"}""")]
    [InlineData("not json")]
    [InlineData("""{"event":"prompt","session":"abcdef12","repo":"\ud800"}""")]
    public async Task ABadReport_Is400(string body)
    {
        var seeded = await SeedAsync();

        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync(seeded.Key, body));
        Assert.Empty(Fixture.Hub.Snapshot(seeded.User).Avatars);
    }

    [Fact]
    public async Task AnOversizedBody_Is400()
    {
        var seeded = await SeedAsync();

        var body = Prompt.Replace("}", $",\"pad\":\"{new string('x', OfficePresenceEndpoint.MaxBytes)}\"}}", StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync(seeded.Key, body));
    }

    [Fact]
    public async Task ABusyKey_IsLimited_ButItsOtherWindowStaysOpen()
    {
        var seeded = await SeedAsync();
        const string Tool = """{"event":"tool_end","session":"abcdef12"}""";
        for (var i = 0; i < OfficePresenceLimiter.ToolEventsPerMinute; i++)
        {
            await PostAsync(seeded.Key, Tool);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, await PostAsync(seeded.Key, Tool));
        Assert.Equal(HttpStatusCode.NoContent, await PostAsync(seeded.Key, Prompt));
    }
}
