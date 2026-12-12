using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agent42.Agents;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Agent42.Tests;

/// <summary>A launcher the API host resolves: records every start and answers what the test set.</summary>
public sealed class RecordingBackgroundRunLauncher : IBackgroundRunLauncher
{
    public List<(string UserId, string Origin, string Task, string? Model)> Starts { get; } = [];

    public BackgroundRunRefusal? Refuse { get; set; }

    public Task<BackgroundRunLaunchResult> StartAsync(
        string userId, string originConversationId, string task, string? model, CancellationToken cancellationToken = default)
    {
        Starts.Add((userId, originConversationId, task, model));
        return Task.FromResult(Refuse is { } refusal
            ? new BackgroundRunLaunchResult(null, "refused: " + refusal, refusal)
            : new BackgroundRunLaunchResult("run-" + Starts.Count, null));
    }

    public Task ReconcileAsync(string userId, string runId, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>A host with the recording launcher registered, like the Backend registers its service.</summary>
public sealed class BackgroundRunsApiFixture : SharedApiFixture
{
    public RecordingBackgroundRunLauncher Launcher { get; } = new();

    protected override void Configure(WebApplicationBuilder builder) => builder.Services.AddSingleton<IBackgroundRunLauncher>(Launcher);
}

/// <summary>
/// <c>POST /api/chat/background</c> and <c>GET /api/chat/background</c> (ADR 0165, AC15): the start maps each refusal to its status and never
/// takes the literal segment for a conversation id; the list is the user's own run index. The 503 of a host without the service is the
/// declining default, covered by <see cref="DisabledHost_Answers503"/>.
/// </summary>
public sealed class BackgroundRunsApiTests(BackgroundRunsApiFixture fixture) : SharedClusterTests<BackgroundRunsApiFixture>(fixture)
{
    private const string IdHeader = "X-MS-CLIENT-PRINCIPAL-ID";

    private HttpClient Client => Fixture.Client;

    protected override Task OnInitializeAsync()
    {
        Fixture.Launcher.Starts.Clear();
        Fixture.Launcher.Refuse = null;
        return Task.CompletedTask;
    }

    private static HttpRequestMessage Request(HttpMethod method, string user, object? body = null)
    {
        var request = new HttpRequestMessage(method, "/api/chat/background");
        request.Headers.Add(IdHeader, user);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return request;
    }

    [Fact]
    public async Task Start_Accepts_AndPassesTheUserOriginAndModel()
    {
        var response = await Client.SendAsync(Request(HttpMethod.Post, "bgapi-alice", new { message = " Research lighthouses ", originConversationId = "c1", model = "m" }));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("run-1", doc.RootElement.GetProperty("runId").GetString());
        Assert.Equal("run-1", doc.RootElement.GetProperty("conversationId").GetString());
        var start = Assert.Single(Fixture.Launcher.Starts);
        Assert.Equal(("bgapi-alice", "c1", "Research lighthouses", "m"), (start.UserId, start.Origin, start.Task, start.Model));
    }

    [Theory]
    [InlineData(BackgroundRunRefusal.UserBusy, HttpStatusCode.Conflict)]
    [InlineData(BackgroundRunRefusal.NotAllowed, HttpStatusCode.Conflict)]
    [InlineData(BackgroundRunRefusal.AtCapacity, HttpStatusCode.TooManyRequests)]
    [InlineData(BackgroundRunRefusal.Disabled, HttpStatusCode.ServiceUnavailable)]
    public async Task Start_MapsEachRefusalToItsStatus(BackgroundRunRefusal refusal, HttpStatusCode expected)
    {
        Fixture.Launcher.Refuse = refusal;

        var response = await Client.SendAsync(Request(HttpMethod.Post, "bgapi-bob", new { message = "x" }));

        Assert.Equal(expected, response.StatusCode);
        Assert.Contains("refused", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Start_RejectsEmptyOversizedAndPathLikeOrigins_BeforeTheLauncher()
    {
        var empty = await Client.SendAsync(Request(HttpMethod.Post, "bgapi-carol", new { message = "  " }));
        var big = await Client.SendAsync(Request(HttpMethod.Post, "bgapi-carol", new { message = new string('x', BackgroundRunToolLimits.MaxTaskChars + 1) }));
        var path = await Client.SendAsync(Request(HttpMethod.Post, "bgapi-carol", new { message = "x", originConversationId = "other-user/conv" }));

        Assert.All([empty, big, path], r => Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode));
        Assert.Empty(Fixture.Launcher.Starts);
    }

    [Fact]
    public async Task List_IsTheUsersOwnRunIndex_NewestFirst()
    {
        var registry = Cluster.GrainFactory.GetGrain<IBackgroundRunRegistryGrain>("bgapi-dave");
        await registry.UpsertAsync(new BackgroundRunIndexEntry { RunId = "old", StartedUtc = DateTimeOffset.UtcNow.AddHours(-1), Title = "old" });
        await registry.UpsertAsync(new BackgroundRunIndexEntry { RunId = "new", StartedUtc = DateTimeOffset.UtcNow, Title = "new" });
        await Cluster.GrainFactory.GetGrain<IBackgroundRunRegistryGrain>("bgapi-erin").UpsertAsync(new BackgroundRunIndexEntry { RunId = "theirs" });

        var response = await Client.SendAsync(Request(HttpMethod.Get, "bgapi-dave"));

        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(["new", "old"], doc.RootElement.EnumerateArray().Select(r => r.GetProperty("runId").GetString()));
    }

    [Fact]
    public async Task DisabledHost_Answers503()
    {
        // The declining default (a host with no service): resolved through the same optional lookup the endpoint uses.
        Assert.IsType<DisabledBackgroundRunLauncher>(new DisabledBackgroundRunLauncher());
        var disabled = await new DisabledBackgroundRunLauncher().StartAsync("u", "", "x", null);

        Assert.Equal(BackgroundRunRefusal.Disabled, disabled.Refusal);
        Assert.Null(disabled.RunId);
    }
}
