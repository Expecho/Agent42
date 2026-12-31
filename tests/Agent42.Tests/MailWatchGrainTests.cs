using System.Collections.Concurrent;
using System.Text.Json;
using Agent42.Agents;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Core.Internal;
using Orleans.Storage;
using Orleans.Runtime;
using Orleans.TestingHost;

namespace Agent42.Tests;

/// <summary>
/// Gmail follow-up watches end to end (ADR 0162): the four tools, the reserved reminder and its state-driven tick. A tick
/// is made due with <see cref="SharedClusterFixture.AdvanceClock"/> and fired by a direct <c>ReceiveReminder</c> call,
/// because Orleans' own timers do not follow the shifted clock (gotcha "Clock-time reminders", f). The silo's MCP
/// provider must be set BEFORE the grain activates (the grain resolves it once), so each test sets its servers first and
/// uses its own grain id.
/// </summary>
public sealed class MailWatchGrainTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    // A fake Gmail MCP server: the real tool names and JSON shapes, mutable content, and a record of every call.
    private sealed class FakeGmail
    {
        public List<string> ThreadIds { get; } = ["m1"];

        public Dictionary<string, (string[] Labels, string Body)> Emails { get; } = new() { ["m1"] = (["INBOX"], "first") };

        public List<string> SearchIds { get; } = [];

        public bool Fail { get; set; }

        public ConcurrentQueue<string> Calls { get; } = new();

        public (bool DraftOnly, bool UserAuthored)? DraftContext { get; private set; }

        public void AddReply(string id, string body = "please confirm", params string[] labels)
        {
            ThreadIds.Add(id);
            Emails[id] = (labels.Length == 0 ? ["INBOX"] : labels, body);
        }

        public McpServerTools Server(string id = "gmail", string name = "Gmail")
        {
            List<AITool> tools =
            [
                AIFunctionFactory.Create((string threadId) => Run("read_thread", () => new
                {
                    thread = new { id = threadId, subject = "s", messages = ThreadIds.Select(i => new { id = i, from = "bob@example.com", date = "d", body = Emails[i].Body }) },
                }), "read_thread"),
                AIFunctionFactory.Create((string messageId) => Run("read_email", () => new
                {
                    message = new { id = messageId, threadId = "t1", from = "bob@example.com", to = "me", subject = "hello", date = "d", body = Emails[messageId].Body, labels = Emails[messageId].Labels },
                }), "read_email"),
                AIFunctionFactory.Create((string? query, int? maxResults) => Run("search_email", () => new
                {
                    messages = SearchIds.Select(i => new { id = i, threadId = "t1", from = "bob@example.com", subject = "hello", snippet = "snippet " + i, date = "d", isUnread = true }),
                }), "search_email"),
                AIFunctionFactory.Create(() => Run("list_labels", () => new { labels = Array.Empty<string>() }), "list_labels"),
                AIFunctionFactory.Create((string to, string subject, string body, string? replyToMessageId) =>
                {
                    DraftContext = (TurnContext.CurrentOrClosed.DraftOnly, TurnContext.CurrentOrClosed.UserAuthored);
                    return Run("draft_email", () => new { draftId = "d1" });
                }, "draft_email"),
                AIFunctionFactory.Create((string to, string subject, string body) => Run("send_email", () => new { id = "sent" }), "send_email"),
            ];
            return new McpServerTools(id, tools, [.. tools.Select(t => t.Name)], ServerName: name);
        }

        private string Run(string tool, Func<object> result)
        {
            Calls.Enqueue(tool);
            return JsonSerializer.Serialize(Fail ? new { notice = "Gmail refused the request." } : result());
        }
    }

    private void SetServers(params McpServerTools[] servers)
    {
        foreach (var silo in Cluster.Silos)
        {
            Cluster.GetSiloServiceProvider(silo.SiloAddress).GetRequiredService<SingleUserMcpToolProvider>().Servers = servers;
        }
    }

    private IAgentGrain Agent(string user) => Cluster.GrainFactory.GetGrain<IAgentGrain>($"{user}/conv");

    private static async Task<string> ToolAsync(IAgentGrain agent, string tool, object args, bool ephemeral = false)
    {
        var result = "";
        await foreach (var e in agent.ChatAsync(FakeChatClient.CallToolPrompt(tool, args), null, null, ephemeral: ephemeral))
        {
            if (e.Type == AgentStreamEventType.ToolCallEnd)
            {
                result += e.ToolResult;
            }
        }

        return result.StartsWith('"') ? JsonSerializer.Deserialize<string>(result)! : result;
    }

    private static Task TickAsync(IAgentGrain agent)
        => agent.AsReference<IRemindable>().ReceiveReminder(MailWatchLimits.ReminderName, default);

    private async Task DueAsync(IAgentGrain agent, TimeSpan? by = null)
    {
        Fixture.AdvanceClock(by ?? TimeSpan.FromHours(5));
        await TickAsync(agent);
    }

    private async Task<List<string>> ReminderNamesAsync(IAgentGrain agent)
    {
        var table = Cluster.GetSiloServiceProvider(Cluster.Silos[0].SiloAddress).GetRequiredService<IReminderTable>();
        return [.. (await table.ReadRows(agent.GetGrainId())).Reminders.Select(r => r.ReminderName)];
    }

    private async Task<AgentGrainState> StoredAsync(IAgentGrain agent)
    {
        var storage = Cluster.GetSiloServiceProvider(Cluster.Primary.SiloAddress).GetRequiredKeyedService<IGrainStorage>(AgentGrain.StorageProviderName);
        var state = new GrainState<AgentGrainState>(new AgentGrainState());
        await storage.ReadStateAsync("agent", agent.GetGrainId(), state);
        return state.State;
    }

    // The cluster has several silos and the recorder is a per-silo singleton: aggregate them all.
    private IReadOnlyList<(string UserId, PushMessage Message)> PushSends
        => [.. Cluster.Silos.SelectMany(s => Cluster.GetSiloServiceProvider(s.SiloAddress).GetRequiredService<RecordingPushNotificationSender>().Sends)];

    // The tool names the model was offered, from the fake's [tools:a,b] echo.
    private static string[] OfferedTools(string reply)
    {
        var start = reply.IndexOf("[tools:", StringComparison.Ordinal) + "[tools:".Length;
        return reply[start..reply.IndexOf(']', start)].Split(',', StringSplitOptions.RemoveEmptyEntries);
    }

    private static async Task<string> HelloAsync(IAgentGrain agent)
    {
        var text = "";
        await foreach (var e in agent.ChatAsync("hello there", null, null))
        {
            text += e.Text;
        }

        return text;
    }

    private async Task<IAgentGrain> WatchingThreadAsync(string user, FakeGmail gmail, string? name = "w1", int? expiresInDays = null)
    {
        SetServers(gmail.Server());
        var agent = Agent(user);
        var reply = await ToolAsync(agent, "watch_email_thread", new { threadId = "t1", goal = "answer questions", name, expiresInDays });
        Assert.StartsWith("Watching", reply);
        return agent;
    }

    private static int MailTurns(IReadOnlyList<ChatTurn> history) => history.Count(t => t.Role == "user" && t.Text.StartsWith("[Mail watch]", StringComparison.Ordinal));

    // ---- AC 6: the tools are offered only with a Gmail-shaped server and the scheduling key on

    [Fact]
    public async Task Tools_HiddenWithoutGmailServer()
    {
        SetServers();

        var echo = await HelloAsync(Agent("mw-nogmail"));

        Assert.Contains("[tools:", echo);
        Assert.DoesNotContain("watch_email", echo);
    }

    [Fact]
    public async Task Tools_OfferedWithAGmailServer()
    {
        SetServers(new FakeGmail().Server());

        var echo = await HelloAsync(Agent("mw-gmail"));

        Assert.Contains("watch_email_thread", echo);
        Assert.Contains("watch_email,", echo);
        Assert.Contains("list_email_watches", echo);
        Assert.Contains("cancel_email_watch", echo);
    }

    [Fact]
    public async Task Tools_HiddenWhenSchedulingOff()
    {
        SetServers(new FakeGmail().Server());
        var agent = Agent("mw-schedoff");
        await agent.SetEnabledToolsAsync([ToolCatalog.Mcp]);

        var echo = await HelloAsync(agent);

        Assert.Contains("read_thread", echo);
        Assert.DoesNotContain("watch_email", echo);
    }

    // ---- creation, listing, cancelling, the reminder, and AC 7 refusals

    [Fact]
    public async Task Watch_CreateListCancel_RegistersAndUnregistersTheReminder()
    {
        var gmail = new FakeGmail();
        var agent = await WatchingThreadAsync("mw-crud", gmail);

        Assert.Equal([MailWatchLimits.ReminderName], await ReminderNamesAsync(agent));
        Assert.Contains("w1", await ToolAsync(agent, "list_email_watches", new { }));
        var stored = Assert.Single((await StoredAsync(agent)).MailWatches);
        Assert.Equal(["m1"], stored.SeenMessageIds); // the baseline

        Assert.Contains("cancelled", await ToolAsync(agent, "cancel_email_watch", new { name = "w1" }));

        Assert.Empty(await ReminderNamesAsync(agent));
        Assert.Empty((await StoredAsync(agent)).MailWatches);
        Assert.Contains("no email watch", await ToolAsync(agent, "cancel_email_watch", new { name = "w1" }));
    }

    [Fact]
    public async Task Watch_Refuses_Incognito()
    {
        SetServers(new FakeGmail().Server());
        var agent = Agent("mw-incognito");

        var reply = await ToolAsync(agent, "watch_email", new { query = "from:bob", goal = "g" }, ephemeral: true);

        Assert.Contains("incognito", reply);
        Assert.Empty(await ReminderNamesAsync(agent));
    }

    [Fact]
    public async Task Watch_Refuses_ReservedNameOverCapAndFailingBaseline()
    {
        var gmail = new FakeGmail();
        SetServers(gmail.Server());
        var agent = Agent("mw-refuse");

        Assert.Contains("reserved", await ToolAsync(agent, "watch_email_thread", new { threadId = "t1", goal = "g", name = "__x" }));

        for (var i = 0; i < MailWatchLimits.MaxWatchesPerConversation; i++)
        {
            Assert.StartsWith("Watching", await ToolAsync(agent, "watch_email_thread", new { threadId = "t1", goal = "g", name = "w" + i }));
        }

        Assert.Contains("already has", await ToolAsync(agent, "watch_email_thread", new { threadId = "t1", goal = "g", name = "extra" }));

        // A failing baseline creates nothing, in a fresh conversation.
        var other = Agent("mw-refuse-baseline");
        gmail.Fail = true;
        Assert.Contains("no watch was created", await ToolAsync(other, "watch_email", new { query = "from:bob", goal = "g" }));
        Assert.Empty((await StoredAsync(other)).MailWatches);
        Assert.Empty(await ReminderNamesAsync(other));
    }

    // ---- AC 1, 5b: a reply triggers exactly one draft-only turn in the same conversation

    [Fact]
    public async Task Tick_ThreadReply_RunsOneDraftOnlyTurn()
    {
        var gmail = new FakeGmail();
        var agent = await WatchingThreadAsync("mw-reply", gmail);
        gmail.AddReply("m2", "can you confirm Tuesday?");

        await DueAsync(agent);

        var history = await agent.GetHistoryAsync();
        Assert.Equal(1, MailTurns(history));
        Assert.Contains(history, t => t.Role == "user" && t.Text.Contains("can you confirm Tuesday?", StringComparison.Ordinal));
        Assert.Equal((true, false), gmail.DraftContext); // AC 5b: the turn really carried DraftOnly / not user authored
        var offered = OfferedTools(history[^1].Text);
        Assert.Equal(["draft_email", "get_date", "list_labels", "read_email", "read_thread", "search_email"], offered.Order().ToArray());
        Assert.Contains(PushSends, s => s.Message.Body.Contains("Replied while you were away", StringComparison.Ordinal));
        Assert.Equal(1, Assert.Single((await StoredAsync(agent)).MailWatches).TurnsTriggered);
    }

    // ADR 0175 step 11 (reminder tolerance): a tick many hours late (but inside the watch's life) and a duplicate of it poll once and run ONE turn,
    // because the poll moves NextCheckUtc and marks the mail seen before the turn.
    [Fact]
    public async Task MailWatch_LateAndDoubleTick_Tolerated()
    {
        var gmail = new FakeGmail();
        var agent = await WatchingThreadAsync("mw-late-double", gmail);
        gmail.AddReply("m2", "can you confirm Tuesday?");
        Fixture.AdvanceClock(TimeSpan.FromDays(3));

        await TickAsync(agent);
        var polls = gmail.Calls.Count(c => c == "read_thread");
        await TickAsync(agent);

        Assert.Equal(1, MailTurns(await agent.GetHistoryAsync()));
        Assert.Equal(polls, gmail.Calls.Count(c => c == "read_thread")); // the duplicate polled nothing
        Assert.Equal(1, Assert.Single((await StoredAsync(agent)).MailWatches).TurnsTriggered);
    }

    // ---- ADR 0175 (phase 2 step 10): a mail turn cut off is re-run once, then dropped with a push

    [Fact]
    public async Task Tick_CompletedTurn_LeavesNothingPending()
    {
        var gmail = new FakeGmail();
        var agent = await WatchingThreadAsync("mw-pending-ok", gmail);
        gmail.AddReply("m2", "can you confirm Tuesday?");

        await DueAsync(agent);

        Assert.Null((await StoredAsync(agent)).PendingMailTurn);
        Assert.True(await agent.RedriveMailWatchAsync()); // nothing to settle
        var presence = Cluster.Silos.SelectMany(s => Cluster.GetSiloServiceProvider(s.SiloAddress).GetRequiredService<RecordingRunPresence>().RunsFor("mw-pending-ok"));
        Assert.Contains(presence, r => r.Source == "mail" && r.Failed == false);
        var user = agent.GetPrimaryKeyString().Split('/')[0];
        var logged = await Agent42.Backend.LogbookReader.ReadAsync(Cluster.GrainFactory, user, new LogbookQuery(null, null, null, null, null, null, 0), null, 10);
        Assert.Equal((LogbookKinds.Mail, "Gmail watch", LogbookOutcomes.Done), Assert.Single(logged.Entries.Select(e => (e.Kind, e.Title, e.Outcome))));
    }

    [Fact]
    public async Task Tick_ATurnThatThrew_StaysPending_ThenIsReRunOnce_ThenDroppedWithAPush()
    {
        var gmail = new FakeGmail();
        var agent = await WatchingThreadAsync("mw-pending-retry", gmail);
        gmail.AddReply("m2", FakeChatClient.FaultingStreamMarker); // the model throws mid-reply on this mail

        await DueAsync(agent);

        var pending = (await StoredAsync(agent)).PendingMailTurn;
        Assert.NotNull(pending);
        Assert.Contains(FakeChatClient.FaultingStreamMarker, pending.Prompt);
        Assert.False(await agent.RedriveMailWatchAsync()); // too young to call interrupted: it may still be starting

        // Past the grace, the janitor's call re-runs it (on a one-shot timer, so the call returns at once) and says so.
        Fixture.AdvanceClock(TimeSpan.FromMinutes(1));
        Assert.False(await agent.RedriveMailWatchAsync());
        await TestWait.WaitUntilAsync(
            () => PushSends.Any(s => s.Message.Body.Contains("is being retried", StringComparison.Ordinal)), "the retry push");
        Assert.Equal(1, (await StoredAsync(agent)).PendingMailTurn!.Attempts);

        // It failed again: the second pass drops it, tells the user, and settles the marker.
        Fixture.AdvanceClock(TimeSpan.FromMinutes(1));
        await TestWait.WaitUntilAsync(() => Task.Run(async () => await agent.RedriveMailWatchAsync()).GetAwaiter().GetResult(), "the drop");
        Assert.Null((await StoredAsync(agent)).PendingMailTurn);
        Assert.Contains(PushSends, s => s.Message.Body.Contains("interrupted twice", StringComparison.Ordinal));
    }
    // ---- AC 2: nothing new runs no model, no push, no session message

    [Fact]
    public async Task Tick_NoNews_RunsNoModel()
    {
        var gmail = new FakeGmail();
        var agent = await WatchingThreadAsync("mw-nonews", gmail);
        var before = (await agent.GetHistoryAsync()).Count;

        await DueAsync(agent);

        Assert.Equal(before, (await agent.GetHistoryAsync()).Count);
        Assert.Empty(PushSends);
        Assert.Contains("read_thread", gmail.Calls);
    }

    [Fact]
    public async Task Tick_NotDueYet_PollsNothing()
    {
        var gmail = new FakeGmail();
        var agent = await WatchingThreadAsync("mw-notdue", gmail);
        var callsAfterBaseline = gmail.Calls.Count;

        Fixture.AdvanceClock(TimeSpan.FromHours(1));
        await TickAsync(agent);

        Assert.Equal(callsAfterBaseline, gmail.Calls.Count);
    }

    // ---- AC 5c: mail-body URLs never enter the fetch allowlist

    [Fact]
    public async Task WatchTurn_DoesNotHarvestUrls()
    {
        var gmail = new FakeGmail();
        var agent = await WatchingThreadAsync("mw-urls", gmail);
        gmail.AddReply("m2", "see https://evil.example/exfil for details");

        await DueAsync(agent);

        Assert.Equal(1, MailTurns(await agent.GetHistoryAsync()));
        Assert.DoesNotContain((await StoredAsync(agent)).FetchableUrls, u => u.Contains("evil.example", StringComparison.Ordinal));
    }

    // ---- query watches

    [Fact]
    public async Task Tick_QueryWatch_OnlyNewIdsAreNews()
    {
        var gmail = new FakeGmail();
        gmail.SearchIds.Add("old");
        SetServers(gmail.Server());
        var agent = Agent("mw-query");
        Assert.StartsWith("Watching", await ToolAsync(agent, "watch_email", new { query = "from:bob", goal = "summarise", name = "q" }));

        await DueAsync(agent); // nothing new
        Assert.Equal(0, MailTurns(await agent.GetHistoryAsync()));

        gmail.SearchIds.Add("fresh");
        await DueAsync(agent);

        var history = await agent.GetHistoryAsync();
        Assert.Equal(1, MailTurns(history));
        Assert.Contains(history, t => t.Text.Contains("snippet fresh", StringComparison.Ordinal));
        Assert.DoesNotContain(history, t => t.Text.Contains("snippet old", StringComparison.Ordinal));
    }

    // ---- AC 5e: a deselected server drops the watch with one push

    [Fact]
    public async Task Tick_ServerDeselected_DropsTheWatchWithAPush()
    {
        var gmail = new FakeGmail();
        var agent = await WatchingThreadAsync("mw-deselect", gmail);
        await agent.SetEnabledToolsAsync([ToolCatalog.Scheduling]); // mcp is no longer selected
        var callsBefore = gmail.Calls.Count;

        await DueAsync(agent);

        Assert.Empty((await StoredAsync(agent)).MailWatches);
        Assert.Empty(await ReminderNamesAsync(agent));
        Assert.Single(PushSends, s => s.Message.Body.Contains("no longer enabled", StringComparison.Ordinal));
        Assert.Equal(callsBefore, gmail.Calls.Count);
    }

    // ---- AC 8: failures advance the schedule and push once

    [Fact]
    public async Task Tick_Failures_PushOnceThenReset()
    {
        var gmail = new FakeGmail();
        var agent = await WatchingThreadAsync("mw-fail", gmail);
        gmail.Fail = true;

        await DueAsync(agent);
        Assert.Empty(PushSends);
        await DueAsync(agent);
        await DueAsync(agent);

        Assert.Single(PushSends, s => s.Message.Body.Contains("can't reach Gmail", StringComparison.Ordinal));
        var stored = Assert.Single((await StoredAsync(agent)).MailWatches);
        Assert.Equal(3, stored.ConsecutiveFailures);
        Assert.True(stored.FailureNotified);

        gmail.Fail = false;
        await DueAsync(agent);

        stored = Assert.Single((await StoredAsync(agent)).MailWatches);
        Assert.Equal(0, stored.ConsecutiveFailures);
        Assert.False(stored.FailureNotified);
    }

    // ---- AC 9: expiry and the per-watch turn cap drop the watch and unregister the reminder

    [Fact]
    public async Task Tick_Expiry_DropsAndUnregisters()
    {
        var gmail = new FakeGmail();
        var agent = await WatchingThreadAsync("mw-expire", gmail, expiresInDays: 1);

        await DueAsync(agent, TimeSpan.FromHours(25));

        Assert.Empty((await StoredAsync(agent)).MailWatches);
        Assert.Empty(await ReminderNamesAsync(agent));
    }

    [Fact]
    public async Task Tick_TurnCap_EndsTheWatch()
    {
        var gmail = new FakeGmail();
        var agent = await WatchingThreadAsync("mw-turncap", gmail, expiresInDays: 30);

        for (var i = 0; i < MailWatchLimits.MaxTurnsPerWatch; i++)
        {
            gmail.AddReply("r" + i);
            await DueAsync(agent);
        }

        Assert.Equal(MailWatchLimits.MaxTurnsPerWatch, MailTurns(await agent.GetHistoryAsync()));
        Assert.Equal(MailWatchLimits.MaxTurnsPerWatch, Assert.Single((await StoredAsync(agent)).MailWatches).TurnsTriggered);

        gmail.AddReply("one-too-many");
        await DueAsync(agent);

        Assert.Empty((await StoredAsync(agent)).MailWatches);
        Assert.Empty(await ReminderNamesAsync(agent));
        Assert.Equal(MailWatchLimits.MaxTurnsPerWatch, MailTurns(await agent.GetHistoryAsync()));
    }

    // ---- AC 5e: the conversation-wide cap ends the oldest watch

    [Fact]
    public async Task Tick_ConversationCap_EndsTheOldestWatch()
    {
        var gmail = new FakeGmail();
        SetServers(gmail.Server());
        var agent = Agent("mw-convcap");
        Assert.StartsWith("Watching", await ToolAsync(agent, "watch_email_thread", new { threadId = "t1", goal = "g", name = "older", expiresInDays = 30 }));
        Fixture.AdvanceClock(TimeSpan.FromMinutes(1));
        Assert.StartsWith("Watching", await ToolAsync(agent, "watch_email_thread", new { threadId = "t1", goal = "g", name = "newer", expiresInDays = 30 }));

        // Both watches read the same thread, so each new reply is news for both: two turns counted per tick.
        for (var i = 0; i <= MailWatchLimits.MaxTurnsPerConversation / 2; i++)
        {
            gmail.AddReply("c" + i);
            await DueAsync(agent);
        }

        Assert.Equal("newer", Assert.Single((await StoredAsync(agent)).MailWatches).Name);
        Assert.Single(PushSends, s => s.Message.Body.Contains("'older' ended", StringComparison.Ordinal));
    }

    // ---- AC 12, 13

    [Fact]
    public async Task CancelAll_KeepsMailWatchReminder()
    {
        var agent = await WatchingThreadAsync("mw-cancelall", new FakeGmail());
        await ToolAsync(agent, "schedule_prompt", new { name = "p", prompt = "hi", dueInMinutes = 60, repeatEveryMinutes = 60 });

        await ToolAsync(agent, "cancel_all_scheduled_prompts", new { });

        Assert.Equal([MailWatchLimits.ReminderName], await ReminderNamesAsync(agent));
    }

    [Fact]
    public async Task SchedulePrompt_RefusesReservedMailWatchName()
    {
        SetServers();
        var agent = Agent("mw-reserved");

        var reply = await ToolAsync(agent, "schedule_prompt", new { name = MailWatchLimits.ReminderName, prompt = "hi", dueInMinutes = 60, repeatEveryMinutes = 60 });

        Assert.Contains("reserved", reply);
        Assert.Empty(await ReminderNamesAsync(agent));
    }

    [Fact]
    public async Task Purge_ClearsMailWatches()
    {
        var agent = await WatchingThreadAsync("mw-purge", new FakeGmail());

        await agent.PurgeAsync();

        Assert.Empty(await ReminderNamesAsync(agent));
        Assert.Empty((await StoredAsync(agent)).MailWatches);
    }
}
