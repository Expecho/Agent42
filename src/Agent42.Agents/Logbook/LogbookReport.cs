using System.ComponentModel;

namespace Agent42.Agents;

/// <summary>A link as a model passes it.</summary>
public sealed record LogbookLinkArg(
    [property: Description("An https address, or a path on this Agent42 site such as /canvas/?c=...")] string Url,
    [property: Description("What the link is, at most 80 characters.")] string? Label = null);

/// <summary>
/// What an agent may log about its own work (ADR 0185): the name, the texts a model reads and the rules, shared by the canvas MCP tool and the chat tool.
/// Too long is refused, not cut, so the agent shortens it itself.
/// </summary>
public static class LogbookReport
{
    public const string ToolName = "log_work";

    /// <summary>How many entries a chat may log in one turn.</summary>
    public const int MaxPerTurn = 3;

    /// <summary>How far back work may be said to have started: a week.</summary>
    public const int MaxStartedMinutesAgo = 10_080;

    public const string TitleArg = "What was done, one line, at most 120 characters.";
    public const string OutcomeArg = "done, partial or failed.";
    public const string SummaryArg = "What came out of it: results, decisions, what is left. Markdown, at most 2000 characters.";
    public const string ProjectArg = "Optional project or repository name, at most 60 characters. Use the same name every time.";
    public const string LinksArg = "Optional, at most 8 links to the results.";

    private const string Rules =
        "Never put secrets, tokens or personal data in it. Text over a limit is refused, not cut. The logbook cannot be read back with a tool.";

    public const string McpDescription =
        "Add one entry to the person's logbook: the lasting record of what their agents did and what came out of it. Call it ONCE, when a piece of " +
        "work ends (also when it failed), not for steps along the way; use canvas widgets for work in progress. " + Rules +
        " Returns an entryId: pass it to correct or extend that entry instead of adding a second one.";

    public const string ChatDescription =
        "Add one entry to the user's logbook, the lasting record of finished work. Use it ONLY when the user asks to log or record something. " + Rules;

    private static readonly string[] Outcomes = [LogbookOutcomes.Done, LogbookOutcomes.Partial, LogbookOutcomes.Failed];

    /// <summary>Why the report is not accepted, or null when it is.</summary>
    public static string? Refusal(string? title, string? outcome, string? summary, string? project, IReadOnlyList<LogbookLinkArg>? links)
        => TextRefusal("title", title, LogbookLimits.MaxTitle, oneLine: true)
            ?? (Outcomes.Contains(outcome) ? null : "outcome must be done, partial or failed.")
            ?? TextRefusal("summary", summary, LogbookLimits.MaxSummary, oneLine: false)
            ?? (string.IsNullOrWhiteSpace(project) ? null : TextRefusal("project", project, LogbookLimits.MaxProject, oneLine: true))
            ?? LinksRefusal(links ?? []);

    /// <summary>The links as an entry stores them.</summary>
    public static IReadOnlyList<LogbookLink> Links(IReadOnlyList<LogbookLinkArg>? links)
        => (links ?? []).Select(l => new LogbookLink(l.Label ?? "", l.Url)).ToList();

    private static string? TextRefusal(string name, string? text, int max, bool oneLine)
        => string.IsNullOrWhiteSpace(text) ? $"{name} is required."
            : text.Length > max ? $"{name} is {text.Length} characters; at most {max} are allowed. Shorten it."
            : oneLine && text.Trim().AsSpan().IndexOfAny('\r', '\n') >= 0 ? $"{name} must be one line."
            : null;

    private static string? LinksRefusal(IReadOnlyList<LogbookLinkArg> links)
        => links.Count > LogbookLimits.MaxLinks ? $"At most {LogbookLimits.MaxLinks} links are allowed."
            : links.Any(l => string.IsNullOrEmpty(l?.Url) || !LogbookLimits.IsAllowedUrl(l.Url)) ? "Every link needs an https address or a path on this site starting with one /."
            : links.Any(l => l.Label?.Length > LogbookLimits.MaxLinkLabel) ? $"A link label is at most {LogbookLimits.MaxLinkLabel} characters."
            : null;
}
