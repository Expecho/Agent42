using System.ComponentModel;
using Agent42.Agents;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agent42.Backend;

/// <summary>Per-key limit on <c>log_work</c>, apart from the canvas write budgets. Per replica (rule 12).</summary>
public sealed class LogbookWriteLimiter(TimeProvider? clock = null)
{
    public const int PerMinute = 20;

    private readonly CanvasWriteLimiter _window = new(clock, PerMinute);

    public bool TryAcquire(string agentId) => _window.TryAcquire(agentId);
}

/// <summary>
/// <c>log_work</c> on the canvas MCP surface (ADR 0185), for every canvas key. Write only: nothing here reads an entry back. The author is the key's
/// agent, never an argument. Services are resolved from the request, for the reason <see cref="CanvasMcpTools"/> gives.
/// </summary>
[McpServerToolType]
public sealed class LogbookMcpTools(IHttpContextAccessor http)
{
    // One text for an unknown id, another key's entry and an entry that was not made with this tool.
    private const string NotFound = "Entry not found.";

    [McpServerTool(Name = LogbookReport.ToolName)]
    [Description(LogbookReport.McpDescription)]
    public async Task<CallToolResult> LogWorkAsync(
        [Description(LogbookReport.TitleArg)] string title,
        [Description(LogbookReport.OutcomeArg)] string outcome,
        [Description(LogbookReport.SummaryArg)] string summary,
        [Description(LogbookReport.ProjectArg)] string? project = null,
        [Description(LogbookReport.LinksArg)] LogbookLinkArg[]? links = null,
        [Description("Optional: how many minutes ago the work started, at most a week.")] int? startedMinutesAgo = null,
        [Description("Optional: the entryId of an entry you logged before. Replaces it; send everything again.")] string? entryId = null,
        [Description(CanvasToolDescriptions.ActorArg)] string? actor = null)
    {
        var caller = CanvasMcpTools.ResolveCaller(http);
        var services = http.HttpContext!.RequestServices;
        if (!services.GetRequiredService<LogbookWriteLimiter>().TryAcquire(caller.Agent.Id))
        {
            return CanvasMcpTools.Refuse($"Too many entries: at most {LogbookWriteLimiter.PerMinute} a minute. Log one entry per piece of work.");
        }

        if (caller.AuthorFor(actor, out var refusal) is not { } author)
        {
            return CanvasMcpTools.Refuse(refusal!);
        }

        refusal = LogbookReport.Refusal(title, outcome, summary, project, links)
            ?? (startedMinutesAgo is < 0 or > LogbookReport.MaxStartedMinutesAgo ? $"startedMinutesAgo is 0 to {LogbookReport.MaxStartedMinutesAgo}." : null);
        if (refusal is not null)
        {
            return CanvasMcpTools.Refuse(refusal);
        }

        LogbookEntry? earlier = null;
        if (!string.IsNullOrEmpty(entryId) && (earlier = await OwnEntryAsync(services, caller, entryId)) is null)
        {
            return CanvasMcpTools.Refuse(NotFound);
        }

        var now = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        var id = await services.GetRequiredService<ILogbookWriter>().WriteAsync(caller.UserId, new LogbookWork(
            LogbookKinds.Agent, $"agent:{Guid.NewGuid():N}", author.Id, author.Name, title, summary, outcome)
        {
            EntryId = earlier?.Id,
            Actor = author.Actor,
            Project = project,
            Links = LogbookReport.Links(links),
            // An entry stays in the month it was made in, so a correction from a later month keeps its place there.
            FinishedAt = earlier is not null && LogbookMonths.OfId(earlier.Id) != LogbookMonths.Of(now) ? earlier.FinishedAt : null,
            StartedAt = startedMinutesAgo is { } minutes ? now.AddMinutes(-minutes) : earlier?.StartedAt,
        });
        if (id is null)
        {
            return CanvasMcpTools.Refuse("The entry was not saved: the logbook could not be reached or this month is full. Try once more later, do not loop.");
        }

        var request = http.HttpContext.Request;
        return CanvasMcpTools.Reply(new { entryId = id, url = $"{request.Scheme}://{request.Host}/office/?view=logbook&log={id}" });
    }

    private static async Task<LogbookEntry?> OwnEntryAsync(IServiceProvider services, CanvasMcpCaller caller, string entryId)
        => LogbookMonths.OfId(entryId) is { } month
            && await services.GetRequiredService<IGrainFactory>().Month(caller.UserId, month).GetAsync(entryId) is { Kind: LogbookKinds.Agent } entry
            && entry.AuthorId == caller.Agent.Id
            ? entry
            : null;
}
