namespace Agent42.Agents;

/// <summary>What a fired app reminder runs: the app's name and input, frozen when it was scheduled (ADR 0182).</summary>
public sealed record AppJob(string App, string Input);

/// <summary>One fired occurrence, handed by the chat grain to the host.</summary>
public sealed record ScheduledAppRun(string UserId, string GrainKey, string ReminderName, AppJob Job);

/// <summary>
/// Runs a fired app reminder outside the grain call, because a build plus a run is too long to hold the chat for.
/// Returns at once. A restart between the tick and the report loses that occurrence.
/// </summary>
public interface IAppScheduleRunner
{
    void Start(ScheduledAppRun run);
}

/// <summary>What the chat is told about a run that had something to say. <see cref="Output"/> is already framed.</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.AppReport")]
public sealed record AppReport(
    [property: Id(0)] string ReminderName,
    [property: Id(1)] string App,
    [property: Id(2)] string Output);
