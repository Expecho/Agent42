using Microsoft.Extensions.Logging;

namespace Agent42.Agents;

/// <summary>What the logbook needs of one presence report (ADR 0185). A closed set: the tool's name goes no further than "it was log_work".</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.LogbookSessionEvent")]
public sealed record LogbookSessionEvent(
    [property: Id(0)] string Session,
    [property: Id(1)] LogbookSessionEventKind Kind,
    [property: Id(2)] string? Repo);

public enum LogbookSessionEventKind
{
    Start,
    ToolEnd,
    LogWork,
    End,
}

/// <summary>
/// One outside client session, keyed <c>{canvas agent id}/{session id}</c>. When it ends without having called <c>log_work</c>, and it was more than a
/// quick look, it leaves a bare entry. Not stored: a session that spans a restart of the server leaves none.
/// </summary>
[Alias("Agent42.Agents.ILogbookSessionGrain")]
public interface ILogbookSessionGrain : IGrainWithStringKey
{
    [Alias("ReportAsync")]
    Task ReportAsync(string userId, string agentName, LogbookSessionEvent report);
}

public sealed class LogbookSessionGrain(ILogbookWriter writer, ILogger<LogbookSessionGrain> logger, TimeProvider? time = null) : Grain, ILogbookSessionGrain
{
    public const int ToolCallsThatCount = 10;
    public static readonly TimeSpan TimeThatCounts = TimeSpan.FromMinutes(5);

    // The default idle collection would forget the session during one long build.
    private static readonly TimeSpan KeepFor = TimeSpan.FromHours(12);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private DateTimeOffset? _firstEvent;
    private bool _startSeen;
    private bool _ended;
    private bool _covered;
    private int _toolCalls;
    private string? _repo;
    private string? _entryId;

    public Task ReportAsync(string userId, string agentName, LogbookSessionEvent report)
    {
        DelayDeactivation(KeepFor);
        _repo = report.Repo ?? _repo;
        if (_ended && report.Kind == LogbookSessionEventKind.Start)
        {
            // A resumed session is a new stretch of work under the same id, with an entry of its own: logging it says nothing about the one before.
            (_ended, _covered, _entryId, _firstEvent, _toolCalls) = (false, false, null, null, 0);
        }

        _firstEvent ??= _time.GetUtcNow();
        switch (report.Kind)
        {
            case LogbookSessionEventKind.Start:
                _startSeen = true;
                return Task.CompletedTask;
            case LogbookSessionEventKind.ToolEnd:
                _toolCalls++;
                return Task.CompletedTask;
            case LogbookSessionEventKind.LogWork:
                return CoverAsync(userId);
            default:
                return EndAsync(userId, agentName, report.Session);
        }
    }

    // The hooks are asynchronous, so this can arrive after the session's end.
    private async Task CoverAsync(string userId)
    {
        _covered = true;
        if (_entryId is not { } id)
        {
            return;
        }

        try
        {
            await GrainFactory.Month(userId, LogbookMonths.OfId(id)!).RemoveAsync(id);
            _entryId = null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Logbook: the bare entry of a session could not be removed");
        }
    }

    private async Task EndAsync(string userId, string agentName, string session)
    {
        if (_ended)
        {
            return;
        }

        _ended = true;
        var now = _time.GetUtcNow();
        var substantial = _toolCalls >= ToolCallsThatCount || (_toolCalls > 0 && now - _firstEvent >= TimeThatCounts);
        if (!_startSeen || _covered || !substantial)
        {
            return;
        }

        var agentId = this.GetPrimaryKeyString().Split('/')[0];
        var stretch = _firstEvent!.Value.ToUnixTimeMilliseconds();
        _entryId = await writer.WriteAsync(userId, new LogbookWork(
            LogbookKinds.Session, $"session:{agentId}:{session}:{stretch}", agentId, agentName, _repo is null ? $"Session {session[..4]}" : $"Session in {_repo}", null,
            LogbookOutcomes.Unreported)
        {
            Project = _repo,
            StartedAt = _firstEvent,
            FinishedAt = now,
        });
    }
}
