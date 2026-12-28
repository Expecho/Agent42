using Agent42.Agents;
using Agent42.Backend;
using Orleans.Core.Internal;

namespace Agent42.Tests;

/// <summary>Which runs of a conversation are logged (ADR 0185), and as what.</summary>
public sealed class LogbookSourceTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private static readonly LogbookQuery Everything = new(null, null, null, null, null, null, 0);

    private async Task<IReadOnlyList<LogbookEntry>> EntriesAsync(string user)
        => (await LogbookReader.ReadAsync(Cluster.GrainFactory, user, Everything, null, 100)).Entries;

    private async Task<IReadOnlyList<LogbookEntry>> WaitAsync(string user, Func<IReadOnlyList<LogbookEntry>, bool> until)
        => await TestWait.WaitForAsync(() => EntriesAsync(user), until, "the logbook entry");

    private async Task<IAgentGrain> AgentRunAsync(string user, string conversation, string prompt)
    {
        await Cluster.GrainFactory.GetGrain<IConversationIndexGrain>(user).TouchAsync(conversation, "Subject of " + conversation, "a1", "Scribe");
        var agent = Cluster.GrainFactory.GetGrain<IAgentGrain>($"{user}/{conversation}");
        await agent.BindAgentAsync(new AgentBinding("a1", "Scribe", "You write.", TestSiloConfigurator.DefaultModel));
        await agent.EnqueuePromptAsync(prompt, null);
        return agent;
    }

    private static async Task DrainAsync(IAsyncEnumerable<AgentStreamEvent> events)
    {
        await foreach (var _ in events)
        {
        }
    }

    [Fact]
    public async Task AgentRuns_MergePerAgent_AndShowTheLatest()
    {
        const string user = "logsrc-api";
        await AgentRunAsync(user, "c1", "hi");
        await WaitAsync(user, e => e.Count == 1);
        await AgentRunAsync(user, "c2", "hi again");

        var entry = Assert.Single(await WaitAsync(user, e => e is [{ Runs: 2 }]));

        Assert.Equal((LogbookKinds.Api, LogbookOutcomes.Done, "Scribe", "Subject of c2"), (entry.Kind, entry.Outcome, entry.Author, entry.Title));
        Assert.Equal("c2", entry.SourceConversationId);
        Assert.Equal("/?c=c2", Assert.Single(entry.Links).Url);
        Assert.NotEqual("No reply.", entry.Summary);
    }

    [Theory]
    [InlineData(FakeChatClient.FaultingStreamMarker)]
    [InlineData(FakeChatClient.ErrorEventMarker)]
    public async Task AnAgentRunThatWentWrong_IsLoggedAsFailed(string prompt)
    {
        var user = "logsrc-failed-" + prompt.Replace(' ', '-');
        await AgentRunAsync(user, "c1", prompt);

        Assert.Equal(LogbookOutcomes.Failed, Assert.Single(await WaitAsync(user, e => e.Count > 0)).Outcome);
    }

    [Fact]
    public async Task AReminder_IsLoggedOncePerDay()
    {
        const string user = "logsrc-reminder";
        var agent = Cluster.GrainFactory.GetGrain<IAgentGrain>($"{user}/c1");
        await DrainAsync(agent.ChatAsync("please remind me to drink water", null));
        Assert.Empty(await EntriesAsync(user));

        await agent.AsReference<IRemindable>().ReceiveReminder("drink-water", default);
        var entry = Assert.Single(await EntriesAsync(user));
        Assert.Equal((LogbookKinds.Reminder, LogbookOutcomes.Done, "Reminder", 1), (entry.Kind, entry.Outcome, entry.Author, entry.Runs));

        // Not a day apart unless the test runs over midnight.
        await agent.AsReference<IRemindable>().ReceiveReminder("drink-water", default);
        Assert.Equal(2, (await EntriesAsync(user)).Sum(e => e.Runs));
    }

    [Fact]
    public async Task OrdinaryIncognitoAndResultTurns_AreNotLogged()
    {
        const string user = "logsrc-none";
        var agent = Cluster.GrainFactory.GetGrain<IAgentGrain>($"{user}/c1");
        await DrainAsync(agent.ChatAsync("hello", null));
        await DrainAsync(Cluster.GrainFactory.GetGrain<IAgentGrain>($"{user}/c2").ChatAsync("hello", null, ephemeral: true));
        // ask_agent (ADR 0070) drains this way.
        await DrainAsync(Cluster.GrainFactory.GetGrain<IAgentGrain>($"{user}/c3").ChatAsync("hello", null, interactive: false));
        var before = (await agent.GetHistoryAsync()).Count;
        await agent.ReceiveFleetResultAsync("task-1", "done");
        await agent.ReceiveBackgroundResultAsync("run-1", "done");
        await TestWait.WaitForAsync(() => agent.GetHistoryAsync(), h => h.Count >= before + 4, "both result turns");

        Assert.Empty(await EntriesAsync(user));
    }

    // A manual delete takes the entries with it (LogbookApiTests); the automatic one shares PurgeAsync and must not.
    [Fact]
    public async Task TheRetentionSweep_KeepsTheEntries()
    {
        const string user = "logsrc-sweep";
        var agent = Cluster.GrainFactory.GetGrain<IAgentGrain>($"{user}/c1");
        await agent.BindAgentAsync(new AgentBinding("a1", "Scribe", "You write.", TestSiloConfigurator.DefaultModel, RetentionMinutes: 60));
        await agent.EnqueuePromptAsync("hi", null);
        await WaitAsync(user, e => e.Count == 1);

        Fixture.AdvanceClock(TimeSpan.FromHours(3));
        await agent.AsReference<IRemindable>().ReceiveReminder(RetentionLimits.SweepReminderName, default);

        Assert.Empty(await agent.GetHistoryAsync());
        Assert.Single(await EntriesAsync(user));
    }
}
