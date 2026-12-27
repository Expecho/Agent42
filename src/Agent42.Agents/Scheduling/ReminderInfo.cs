namespace Agent42.Agents;

/// <summary>
/// Metadata about a reminder scheduled for a conversation. It is persisted alongside
/// the agent session; when the underlying Orleans reminder ticks, <see cref="Prompt"/>
/// is sent to the agent as a user message.
/// </summary>
/// <remarks>
/// A legacy reminder has <see cref="DueInMinutes"/>/<see cref="RepeatEveryMinutes"/> and no schedule. A
/// clock-time one has a <see cref="Schedule"/> and <see cref="NextDueUtc"/>; its interval fields are 0.
/// </remarks>
[GenerateSerializer]
[Alias("Agent42.Agents.ReminderInfo")]
public sealed record ReminderInfo(
    [property: Id(0)] string Name,
    [property: Id(1)] string Prompt,
    [property: Id(2)] double DueInMinutes,
    [property: Id(3)] double RepeatEveryMinutes,
    [property: Id(4)] DateTimeOffset CreatedAt,
    [property: Id(5)] int TimesFired,
    // Clock-time reminders only (null on a legacy interval reminder, which takes the unchanged legacy path).
    // Schedule is the calendar rule frozen in the zone it was created in; NextDueUtc is the occurrence the next
    // tick represents, which makes the tick idempotent (a tick before it does nothing).
    [property: Id(6)] ReminderSchedule? Schedule = null,
    [property: Id(7)] DateTimeOffset? NextDueUtc = null,
    // An app reminder (ADR 0182): the tick runs this app with this input instead of sending Prompt to the model.
    [property: Id(8)] string? AppName = null,
    [property: Id(9)] string? AppInput = null);
