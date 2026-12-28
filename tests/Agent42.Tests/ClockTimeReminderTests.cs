using System.Globalization;
using Agent42.Agents;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Core.Internal;
using Orleans.Runtime;
using Orleans.TestingHost;

namespace Agent42.Tests;

/// <summary>
/// Clock-time reminders end to end: the tool, the state-driven tick and the zone-aware get_date. A reminder is made
/// due by shifting the silo clock (<see cref="SharedClusterFixture.AdvanceClock"/>) and fired with a direct
/// <c>ReceiveReminder</c> call, because Orleans' own timers do not follow the shifted clock. Every test uses its own
/// grain id; the 60-minute heartbeat and the one-minute floor keep a real tick from landing mid-test.
/// 07:30 tomorrow in Amsterdam is never inside a DST gap, so these tests are stable on any date.
/// </summary>
public sealed class ClockTimeReminderTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private const string ZoneId = "Europe/Amsterdam";
    private const string Prompt = "Say good morning.";

    private static TimeZoneInfo Zone => TimeZoneInfo.FindSystemTimeZoneById(ZoneId);

    // Tomorrow 07:30 local, as the tool's `at` text and as the instant it means.
    private static (string At, DateTimeOffset Instant) TomorrowAt0730()
    {
        var local = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Zone).Date.AddDays(1).AddHours(7).AddMinutes(30);
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        return (
            unspecified.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture),
            new DateTimeOffset(unspecified, Zone.GetUtcOffset(unspecified)).ToUniversalTime());
    }

    private IAgentGrain Agent(string user) => Cluster.GrainFactory.GetGrain<IAgentGrain>($"{user}/conv");

    private Task SetZoneAsync(string user, string? zone) =>
        Cluster.GrainFactory.GetGrain<IUserProfileGrain>(user).SaveAsync(new UserProfile("en-US", TimeZone: zone));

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

        // The stream carries the tool result as JSON: a string result arrives quoted and escaped.
        return result.StartsWith('"') ? System.Text.Json.JsonSerializer.Deserialize<string>(result)! : result;
    }

    private static async Task<string> ScheduleAsync(IAgentGrain agent, object args) =>
        await ToolAsync(agent, "schedule_prompt", args);

    private static Task TickAsync(IAgentGrain agent, string name = "r") =>
        agent.AsReference<IRemindable>().ReceiveReminder(name, default);

    private static async Task<int> PromptRunsAsync(IAgentGrain agent) =>
        (await agent.GetHistoryAsync()).Count(t => t.Role == "user" && t.Text == Prompt);

    private async Task<ReminderEntry?> RowAsync(IAgentGrain agent, string name)
    {
        var table = Cluster.GetSiloServiceProvider(Cluster.Silos[0].SiloAddress).GetRequiredService<IReminderTable>();
        return await table.ReadRow(agent.GetGrainId(), name);
    }

    // Schedules "r" at tomorrow 07:30 with the given repeat, and returns the agent and the first due instant.
    private async Task<(IAgentGrain Agent, DateTimeOffset Due)> ScheduledAsync(string user, string repeat = "daily")
    {
        await SetZoneAsync(user, ZoneId);
        var agent = Agent(user);
        var (at, due) = TomorrowAt0730();
        Assert.Contains("scheduled", await ScheduleAsync(agent, new { name = "r", prompt = Prompt, at, repeat }));
        return (agent, due);
    }

    [Fact]
    public async Task SchedulePrompt_At_UsesStoredZone()
    {
        const string user = "clock-zone-user";
        await SetZoneAsync(user, ZoneId);
        var agent = Agent(user);
        var (at, due) = TomorrowAt0730();

        var reply = await ScheduleAsync(agent, new { name = "r", prompt = Prompt, at });

        Assert.Contains("scheduled", reply);
        var reminder = Assert.Single(await agent.GetScheduledPromptsAsync());
        Assert.Equal(due, reminder.NextDueUtc);
        Assert.Equal(ZoneId, reminder.Schedule!.TimeZoneId);
        Assert.True(reminder.Schedule.IsOnce);
    }

    // The registered period is the heartbeat, not the recurrence: Orleans' period is fixed and it never replays a miss.
    [Fact]
    public async Task SchedulePrompt_At_RegistersHourlyHeartbeat()
    {
        var (agent, _) = await ScheduledAsync("clock-heartbeat-user");

        var row = await RowAsync(agent, "r");

        Assert.NotNull(row);
        Assert.Equal(TimeSpan.FromMinutes(SchedulingLimits.HeartbeatMinutes), row.Period);
    }

    [Fact]
    public async Task SchedulePrompt_At_WithoutZone_IsRefused()
    {
        var agent = Agent("clock-nozone-user");

        var reply = await ScheduleAsync(agent, new { name = "r", prompt = Prompt, at = TomorrowAt0730().At });

        Assert.Contains("Preferences", reply);
        Assert.Empty(await agent.GetScheduledPromptsAsync());
        Assert.Null(await RowAsync(agent, "r"));
    }

    [Theory]
    [InlineData("2020-01-01T09:00", null, null, "in the past")]
    [InlineData("next tuesday", null, null, "yyyy-MM-ddTHH:mm")]
    [InlineData("TOMORROW", "weekdays", 2, "must be 1 for repeat 'weekdays'")]
    [InlineData("TOMORROW", "fortnightly", null, "`repeat` must be one of")]
    public async Task SchedulePrompt_InvalidArguments_AreRefused(string at, string? repeat, int? every, string expected)
    {
        var user = "clock-invalid-" + Guid.NewGuid().ToString("N");
        await SetZoneAsync(user, ZoneId);
        var agent = Agent(user);
        if (at == "TOMORROW")
        {
            at = TomorrowAt0730().At;
        }

        var reply = await ScheduleAsync(agent, new { name = "r", prompt = Prompt, at, repeat, every });

        Assert.Contains(expected, reply);
        Assert.Empty(await agent.GetScheduledPromptsAsync());
    }

    [Fact]
    public async Task SchedulePrompt_BothModesOrNeither_IsRefused()
    {
        var user = "clock-modes-" + Guid.NewGuid().ToString("N");
        await SetZoneAsync(user, ZoneId);
        var agent = Agent(user);

        var both = await ScheduleAsync(agent, new
        {
            name = "r",
            prompt = Prompt,
            at = TomorrowAt0730().At,
            dueInMinutes = 5,
            repeatEveryMinutes = 5,
        });
        var neither = await ScheduleAsync(agent, new { name = "r", prompt = Prompt });

        Assert.Contains("not both", both);
        Assert.Contains("Say when", neither);
        Assert.Empty(await agent.GetScheduledPromptsAsync());
    }

    [Fact]
    public async Task SchedulePrompt_LegacyArguments_StillWork()
    {
        var agent = Agent("clock-legacy-user");

        var reply = await ScheduleAsync(agent, new { name = "r", prompt = Prompt, dueInMinutes = 60, repeatEveryMinutes = 60 });

        Assert.Contains("scheduled", reply);
        var reminder = Assert.Single(await agent.GetScheduledPromptsAsync());
        Assert.Null(reminder.Schedule);
        Assert.Null(reminder.NextDueUtc);
        Assert.Equal(60, reminder.DueInMinutes);
    }

    [Fact]
    public async Task EphemeralChat_ClockScheduling_IsRefused_NoReminderRegistered()
    {
        const string user = "clock-incognito-user";
        await SetZoneAsync(user, ZoneId);
        var agent = Agent(user);

        var reply = await ToolAsync(agent, "schedule_prompt", new { name = "r", prompt = Prompt, at = TomorrowAt0730().At }, ephemeral: true);

        Assert.Contains("incognito", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await agent.GetScheduledPromptsAsync());
        Assert.Null(await RowAsync(agent, "r"));
    }

    [Fact]
    public async Task ReceiveReminder_Heartbeat_BeforeDue_DoesNothing()
    {
        var (agent, due) = await ScheduledAsync("clock-stray-user");
        var before = (await agent.GetHistoryAsync()).Count;

        await TickAsync(agent);

        Assert.Equal(before, (await agent.GetHistoryAsync()).Count);
        var reminder = Assert.Single(await agent.GetScheduledPromptsAsync());
        Assert.Equal(0, reminder.TimesFired);
        Assert.Equal(due, reminder.NextDueUtc);
    }

    [Fact]
    public async Task ReceiveReminder_Recurring_AdvancesWithoutDrift_AndThePostRunWriteKeepsIt()
    {
        var (agent, due) = await ScheduledAsync("clock-recurring-user");
        Fixture.AdvanceClock(due - DateTimeOffset.UtcNow + TimeSpan.FromMinutes(3));

        await TickAsync(agent);

        Assert.Equal(1, await PromptRunsAsync(agent));
        var reminder = Assert.Single(await agent.GetScheduledPromptsAsync());
        Assert.Equal(1, reminder.TimesFired);
        // The next occurrence is the same local time the day after, counted from the schedule, not from "now":
        // the post-run write merged TimesFired only and left the advanced NextDueUtc alone.
        Assert.Equal(reminder.Schedule!.NextOccurrence(due), reminder.NextDueUtc);
        Assert.Equal("07:30", TimeZoneInfo.ConvertTime(reminder.NextDueUtc!.Value, Zone).ToString("HH:mm", CultureInfo.InvariantCulture));
        Assert.NotNull(await RowAsync(agent, "r"));
    }

    [Fact]
    public async Task ReceiveReminder_OneShot_IsRemovedAfterFiring()
    {
        var (agent, due) = await ScheduledAsync("clock-oneshot-user", "once");
        Fixture.AdvanceClock(due - DateTimeOffset.UtcNow + TimeSpan.FromMinutes(3));

        await TickAsync(agent);

        Assert.Equal(1, await PromptRunsAsync(agent));
        Assert.Empty(await agent.GetScheduledPromptsAsync()); // not re-inserted by the post-run write
        Assert.Null(await RowAsync(agent, "r"));
    }

    [Fact]
    public async Task ReceiveReminder_OneShot_TurnThrows_IsRetried_ThenDroppedWhenTooLate()
    {
        const string user = "clock-retry-user";
        await SetZoneAsync(user, ZoneId);
        var agent = Agent(user);
        var (at, due) = TomorrowAt0730();
        await ScheduleAsync(agent, new { name = "r", prompt = FakeChatClient.FaultingStreamMarker, at });
        Fixture.AdvanceClock(due - DateTimeOffset.UtcNow + TimeSpan.FromMinutes(3));

        await Assert.ThrowsAnyAsync<Exception>(() => TickAsync(agent));

        // Still registered and still due, so the next heartbeat tries again (inside the grace window)...
        Assert.Single(await agent.GetScheduledPromptsAsync());
        Assert.NotNull(await RowAsync(agent, "r"));
        // The failed run is in the logbook (ADR 0185).
        var logged = await Agent42.Backend.LogbookReader.ReadAsync(Cluster.GrainFactory, user, new LogbookQuery(null, null, null, null, null, null, 0), null, 10);
        Assert.Equal((LogbookKinds.Reminder, LogbookOutcomes.Failed), (Assert.Single(logged.Entries).Kind, logged.Entries[0].Outcome));
        await Assert.ThrowsAnyAsync<Exception>(() => TickAsync(agent));

        // ...and once the grace window has passed the occurrence is dropped without another attempt.
        Fixture.AdvanceClock(TimeSpan.FromMinutes(SchedulingLimits.GraceMinutes));
        await TickAsync(agent);
        Assert.Empty(await agent.GetScheduledPromptsAsync());
        Assert.Null(await RowAsync(agent, "r"));
    }

    // ADR 0175 step 11 (reminder tolerance): a tick that arrives late (within the grace) and a duplicate of it run the prompt ONCE: the first tick
    // advances NextDueUtc before the run, so the second finds nothing due.
    [Fact]
    public async Task SchedulePrompt_LateAndDoubleTick_Tolerated()
    {
        var (agent, due) = await ScheduledAsync("clock-double-user");
        Fixture.AdvanceClock(due - DateTimeOffset.UtcNow + TimeSpan.FromMinutes(SchedulingLimits.GraceMinutes - 10));

        await TickAsync(agent);
        await TickAsync(agent);

        Assert.Equal(1, await PromptRunsAsync(agent));
        Assert.Equal(1, Assert.Single(await agent.GetScheduledPromptsAsync()).TimesFired);
    }

    [Fact]
    public async Task ReceiveReminder_LateWithinGrace_Runs()
    {
        var (agent, due) = await ScheduledAsync("clock-grace-user");
        Fixture.AdvanceClock(due - DateTimeOffset.UtcNow + TimeSpan.FromMinutes(SchedulingLimits.GraceMinutes - 10));

        await TickAsync(agent);

        Assert.Equal(1, await PromptRunsAsync(agent));
    }

    [Theory]
    [InlineData("daily")]
    [InlineData("once")]
    public async Task ReceiveReminder_LateBeyondGrace_IsSkipped(string repeat)
    {
        var (agent, due) = await ScheduledAsync("clock-late-" + repeat, repeat);
        Fixture.AdvanceClock(due - DateTimeOffset.UtcNow + TimeSpan.FromMinutes(SchedulingLimits.GraceMinutes + 10));

        await TickAsync(agent);

        Assert.Equal(0, await PromptRunsAsync(agent)); // no model run: the prompt never reached the history
        if (repeat == "once")
        {
            Assert.Empty(await agent.GetScheduledPromptsAsync());
            Assert.Null(await RowAsync(agent, "r"));
        }
        else
        {
            var reminder = Assert.Single(await agent.GetScheduledPromptsAsync());
            Assert.Equal(0, reminder.TimesFired);
            Assert.True(reminder.NextDueUtc > due); // moved on to the next occurrence
        }
    }

    [Fact]
    public async Task ReceiveReminder_LongOutage_SkipsMissedOccurrences()
    {
        var (agent, due) = await ScheduledAsync("clock-outage-user");
        Fixture.AdvanceClock(due - DateTimeOffset.UtcNow + TimeSpan.FromDays(10) + TimeSpan.FromHours(2));

        await TickAsync(agent);

        Assert.Equal(0, await PromptRunsAsync(agent));
        var reminder = Assert.Single(await agent.GetScheduledPromptsAsync());
        var now = DateTimeOffset.UtcNow + TimeSpan.FromDays(11); // roughly: the shifted clock
        Assert.True(reminder.NextDueUtc > now - TimeSpan.FromDays(1));
        Assert.True(reminder.NextDueUtc < now + TimeSpan.FromDays(2)); // the next one, not a burst of ten
        Assert.Equal("07:30", TimeZoneInfo.ConvertTime(reminder.NextDueUtc!.Value, Zone).ToString("HH:mm", CultureInfo.InvariantCulture));
    }

    // AC10: with no model the occurrence is skipped but the schedule still advances, or it would re-fire every heartbeat.
    [Fact]
    public async Task ReceiveReminder_NoModel_StillAdvances()
    {
        const string user = "clock-nomodel-user";
        var builder = new TestClusterBuilder(1);
        builder.Options.ConfigureFileLogging = false;
        builder.AddSiloBuilderConfigurator<NoModelSiloConfigurator>();
        await using var cluster = builder.Build();
        await cluster.DeployAsync();
        var services = cluster.GetSiloServiceProvider(cluster.Primary.SiloAddress);
        var provider = services.GetRequiredService<SwitchableChatClientFactoryProvider>();
        provider.HasModel = true;
        await cluster.GrainFactory.GetGrain<IUserProfileGrain>(user).SaveAsync(new UserProfile("en-US", TimeZone: ZoneId));
        var agent = cluster.GrainFactory.GetGrain<IAgentGrain>($"{user}/conv");
        var (at, due) = TomorrowAt0730();
        await foreach (var _ in agent.ChatAsync(
            FakeChatClient.CallToolPrompt("schedule_prompt", new { name = "r", prompt = Prompt, at, repeat = "daily" }), null))
        {
        }

        provider.HasModel = false;
        await agent.AsReference<IGrainManagementExtension>().DeactivateOnIdle();
        agent = cluster.GrainFactory.GetGrain<IAgentGrain>($"{user}/conv");
        services.GetRequiredService<TestTimeProvider>().Offset = due - DateTimeOffset.UtcNow + TimeSpan.FromMinutes(3);

        await agent.AsReference<IRemindable>().ReceiveReminder("r", default);

        Assert.Equal(0, (await agent.GetHistoryAsync()).Count(t => t.Text == Prompt));
        var reminder = Assert.Single(await agent.GetScheduledPromptsAsync());
        Assert.Equal(0, reminder.TimesFired);
        Assert.True(reminder.NextDueUtc > due);
    }

    [Fact]
    public async Task GetDate_UsesStoredZone()
    {
        const string user = "clock-getdate-user";
        await SetZoneAsync(user, "Asia/Tokyo");

        var reply = await ToolAsync(Agent(user), "get_date", new { });

        Assert.Contains("Asia/Tokyo", reply);
        Assert.Contains("UTC+09:00", reply);
    }

    [Fact]
    public async Task GetDate_WithoutZone_IsUnchanged()
    {
        var reply = await ToolAsync(Agent("clock-getdate-nozone-user"), "get_date", new { });

        Assert.DoesNotContain("UTC+", reply);
        Assert.True(DateTime.TryParse(reply, CultureInfo.InvariantCulture, out _), reply);
    }
}
