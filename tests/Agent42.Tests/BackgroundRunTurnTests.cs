using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>
/// A single-agent background run (ADR 0165) through a real grain, AC14: it is non-interactive (a client tool answers
/// "unavailable" at once instead of stalling the stream) yet it publishes the stop handle, so Stop cancels it.
/// </summary>
public sealed class BackgroundRunTurnTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private const int Cap = 25;

    private IAgentGrain Agent(string key) => Cluster.GrainFactory.GetGrain<IAgentGrain>(key);

    private static async Task<List<AgentStreamEvent>> CollectAsync(IAsyncEnumerable<AgentStreamEvent> stream)
    {
        var events = new List<AgentStreamEvent>();
        await foreach (var evt in stream)
        {
            events.Add(evt);
        }

        return events;
    }

    [Fact]
    public async Task ClientToolsDeclined()
    {
        var agent = Agent("bgrun-clienttool-user/conv");
        var prompt = FakeChatClient.CallToolPrompt(ClientToolLimits.ConfirmAction, new { action = "Delete the draft" });

        // Even when the caller advertises client tools and asks for interactive, a background run has no browser to answer them.
        var started = DateTimeOffset.UtcNow;
        var events = await CollectAsync(agent.ChatAsync(
            prompt, null, interactive: true, clientTools: [ClientToolLimits.ConfirmAction], backgroundRunMaxToolIterations: Cap));

        Assert.DoesNotContain(events, e => e.ClientTool == true);
        Assert.Contains("unavailable", string.Concat(events.Where(e => e.Type == AgentStreamEventType.TextDelta).Select(e => e.Text)), StringComparison.Ordinal);
        Assert.DoesNotContain(events, e => e.Type == AgentStreamEventType.Suggestions);
        Assert.Equal(AgentStreamEventType.Done, events[^1].Type);
        Assert.True(DateTimeOffset.UtcNow - started < TestSiloConfigurator.ClientToolWait, "it waited for nobody");
    }

    [Fact]
    public async Task StopCancelsBackgroundRun()
    {
        var agent = Agent("bgrun-stop-user/conv");
        var events = new List<AgentStreamEvent>();
        await using var stream = agent.ChatAsync(
            FakeChatClient.SlowStreamMarker + " tell me a long story", null, interactive: false, backgroundRunMaxToolIterations: Cap)
            .GetAsyncEnumerator();

        // Parked mid-reply: the first text has streamed, so the turn is in flight and its handle is published.
        while (await stream.MoveNextAsync())
        {
            events.Add(stream.Current);
            if (stream.Current.Type == AgentStreamEventType.TextDelta)
            {
                break;
            }
        }

        await agent.StopAsync();
        while (await stream.MoveNextAsync())
        {
            events.Add(stream.Current);
        }

        Assert.True(events[^1].Stopped);
    }

    // The contrast that makes the test above mean something: the SAME non-interactive turn without the marker publishes
    // no handle (the gateway/agent-run shape), so Stop does nothing and the turn completes.
    [Fact]
    public async Task StopDoesNothing_ForANonInteractiveTurnThatIsNotABackgroundRun()
    {
        var agent = Agent("bgrun-nostop-user/conv");
        var events = new List<AgentStreamEvent>();
        await using var stream = agent.ChatAsync(
            FakeChatClient.SlowStreamMarker + " tell me a long story", null, interactive: false).GetAsyncEnumerator();
        while (await stream.MoveNextAsync())
        {
            events.Add(stream.Current);
            if (stream.Current.Type == AgentStreamEventType.TextDelta)
            {
                break;
            }
        }

        await agent.StopAsync();
        while (await stream.MoveNextAsync())
        {
            events.Add(stream.Current);
        }

        Assert.Null(events[^1].Stopped);
    }

    [Fact]
    public async Task BackgroundRunRecord_IsWriteOnce_AndFinishesExactlyOnce()
    {
        var agent = Agent("bgrun-record-user/conv");
        var started = DateTimeOffset.UtcNow;

        await agent.StartBackgroundRunAsync(new BackgroundRunRecord { RunId = "conv", OriginConversationId = "origin", StartedUtc = started });
        await agent.StartBackgroundRunAsync(new BackgroundRunRecord { RunId = "other", OriginConversationId = "x", StartedUtc = started });
        Assert.Equal("origin", (await agent.GetBackgroundRunAsync())!.OriginConversationId);

        var first = await agent.FinishBackgroundRunAsync(BackgroundRunStatus.Stopped, "stopped", started.AddMinutes(1));
        var second = await agent.FinishBackgroundRunAsync(BackgroundRunStatus.Failed, "boom", started.AddMinutes(2));

        Assert.Equal(BackgroundRunStatus.Stopped, first!.Status);
        Assert.Null(second);
        Assert.Equal(BackgroundRunStatus.Stopped, (await agent.GetBackgroundRunAsync())!.Status);
        Assert.Null(await Agent("bgrun-notarun-user/conv").FinishBackgroundRunAsync(BackgroundRunStatus.Failed, null, started));
    }
}
