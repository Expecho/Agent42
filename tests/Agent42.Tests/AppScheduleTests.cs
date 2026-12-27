using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Runtime;

namespace Agent42.Tests;

public sealed class AppScheduleTests(AppsClusterFixture fixture) : AppGrainTests(fixture)
{
    private async Task<IAgentGrain> ScheduledChatAsync(string user, string input, bool once = false)
    {
        await ApproveAsync(user);
        var chat = Chat(user);
        await chat.SetEnabledToolsAsync([ToolCatalog.AppBuilder, ToolCatalog.AppKey("greet")]);
        object args = once
            ? new { name = "job", app = "greet", input, at = DateTime.UtcNow.AddMinutes(30).ToString("yyyy-MM-ddTHH:mm") }
            : new { name = "job", app = "greet", input, dueInMinutes = 60, repeatEveryMinutes = 60 };
        if (once)
        {
            var profile = Cluster.GrainFactory.GetGrain<IUserProfileGrain>(user);
            await profile.SaveAsync((await profile.GetAsync()) with { TimeZone = "UTC" });
        }

        await ReplyAsync(chat, FakeChatClient.CallToolPrompt(AppToolLimits.ScheduleName, args));
        Assert.Single(await chat.GetScheduledPromptsAsync());
        return chat;
    }

    private async Task FireAsync(IAgentGrain chat)
    {
        await chat.AsReference<IRemindable>().ReceiveReminder("job", default);
        foreach (var silo in Cluster.Silos)
        {
            var runner = (AppScheduleRunner)Cluster.GetSiloServiceProvider(silo.SiloAddress)
                .GetRequiredService<IAppScheduleRunner>();
            await runner.LastRun;
        }
    }

    private int Pushes(string user) =>
        Cluster.Silos.Sum(silo => Cluster.GetSiloServiceProvider(silo.SiloAddress)
            .GetRequiredService<RecordingPushNotificationSender>().Sends.Count(s => s.UserId == user));

    [Fact]
    public async Task Output_becomes_a_reply_from_a_model_with_no_tools_and_one_push()
    {
        var chat = await ScheduledChatAsync("job-inject", "inject");
        var before = (await chat.GetHistoryAsync()).Count;

        await FireAsync(chat);

        var turns = (await chat.GetHistoryAsync()).Skip(before).ToList();
        Assert.Equal(2, turns.Count);
        Assert.Contains("<app-output>", turns[0].Text);
        Assert.Contains("[tools:]", turns[1].Text);
        Assert.Single(await chat.GetScheduledPromptsAsync());
        Assert.Equal(1, Pushes("job-inject"));
    }

    [Fact]
    public async Task The_report_turn_cannot_be_regenerated()
    {
        var chat = await ScheduledChatAsync("job-edit", "hello");
        await FireAsync(chat);
        var users = (await chat.GetHistoryAsync()).Where(t => t.Role == "user").ToList();

        var outcome = await chat.TruncateLastTurnAsync(users.Count, ConversationForking.HistoryTextHash(users[^1].Text), false);

        Assert.Equal(HistoryEditOutcome.Unsupported, outcome);
    }

    [Fact]
    public async Task A_silent_run_adds_nothing()
    {
        var chat = await ScheduledChatAsync("job-silent", "silent");
        var before = (await chat.GetHistoryAsync()).Count;

        await FireAsync(chat);

        Assert.Equal(before, (await chat.GetHistoryAsync()).Count);
        Assert.Equal(0, Pushes("job-silent"));
    }

    [Fact]
    public async Task A_report_for_a_deleted_chat_writes_nothing()
    {
        var chat = await ScheduledChatAsync("job-deleted", "hello");
        await chat.PurgeAsync();

        Assert.True(await chat.ReportAppRunAsync(new AppReport("job", "greet", "late")));

        Assert.Empty(await chat.GetHistoryAsync());
        Assert.Equal(0, Pushes("job-deleted"));
    }

    [Fact]
    public async Task An_unticked_app_keeps_its_schedule_but_does_not_run()
    {
        var chat = await ScheduledChatAsync("job-off", "off-input");
        await chat.SetEnabledToolsAsync([ToolCatalog.AppBuilder]);

        await FireAsync(chat);

        Assert.DoesNotContain(AppsClusterFixture.Runner.Requests, r => r.Input == "off-input");
        Assert.Single(await chat.GetScheduledPromptsAsync());
    }

    [Fact]
    public async Task A_failing_app_is_reported_once()
    {
        var chat = await ScheduledChatAsync("job-fail", "fail");
        var before = (await chat.GetHistoryAsync()).Count;

        await FireAsync(chat);
        await FireAsync(chat);

        Assert.Equal(before + 2, (await chat.GetHistoryAsync()).Count);
        Assert.Equal(1, Pushes("job-fail"));
    }

    [Fact]
    public async Task A_one_shot_is_consumed_before_it_runs()
    {
        var chat = await ScheduledChatAsync("job-once", "silent", once: true);
        Fixture.AdvanceClock(TimeSpan.FromMinutes(31));

        await FireAsync(chat);

        Assert.Empty(await chat.GetScheduledPromptsAsync());
    }

    [Fact]
    public async Task An_app_that_is_not_ticked_cannot_be_scheduled()
    {
        await ApproveAsync("job-unticked");
        var chat = Chat("job-unticked");

        var reply = await ReplyAsync(chat, FakeChatClient.CallToolPrompt(
            AppToolLimits.ScheduleName, new { name = "job", app = "greet", dueInMinutes = 5, repeatEveryMinutes = 5 }));

        Assert.Contains("can't be scheduled", reply);
        Assert.Empty(await chat.GetScheduledPromptsAsync());
    }
}
