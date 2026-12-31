using System.Text;
using System.Text.Encodings.Web;

namespace Agent42.Agents;

/// <summary>What an entry may hold and how long it stays (ADR 0185).</summary>
public static class LogbookLimits
{
    public const int MaxTitle = 120;
    public const int MaxAutoSummary = 1000;
    public const int MaxSummary = 2000;
    public const int MaxProject = 60;
    public const int MaxLinks = 8;
    public const int MaxLinkLabel = 80;
    public const int MaxLinkUrl = 500;
    public const int MaxProjects = 100;

    /// <summary>What a summary is cut to when its month runs out of room.</summary>
    public const int TrimmedSummary = 200;

    /// <summary>The estimated size one month may reach. A Cosmos item stops at 2 MB.</summary>
    public const int MaxMonthBytes = 1_500_000;

    /// <summary>How long a month is kept after its last day.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(365);

    // Property names, type names, dates and ids of one entry, and of one link, in the stored JSON.
    private const int EntryOverhead = 1200;
    private const int LinkOverhead = 160;

    /// <summary>An upper bound on what an entry takes in the stored JSON. Counts escaped text: a quote or a newline grows when written.</summary>
    public static int EstimateBytes(LogbookEntry entry)
        => EntryOverhead + Escaped(entry.Id) + Escaped(entry.AuthorId) + Escaped(entry.Author) + Escaped(entry.Actor) + Escaped(entry.Title)
            + Escaped(entry.Summary) + Escaped(entry.Project) + Escaped(entry.SourceConversationId) + Escaped(entry.SourceTaskId)
            + entry.Links.Sum(l => LinkOverhead + Escaped(l.Label) + Escaped(l.Url));

    // The default encoder writes every non-ASCII character as six ASCII ones, which is never less than its UTF-8 size.
    private static int Escaped(string? text) => text is null ? 0 : JavaScriptEncoder.Default.Encode(text).Length;

    /// <summary>Whether a link may be stored: https, or a path on this site. Browsers read <c>//host</c> and <c>/\host</c> as another site, and
    /// drop control characters inside an address, so none of those pass.</summary>
    public static bool IsAllowedUrl(string url)
    {
        if (url.Length is 0 or > MaxLinkUrl || url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\'))
        {
            return false;
        }

        return url[0] == '/'
            ? !url.StartsWith("//", StringComparison.Ordinal)
            : Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
    }

    /// <summary>The text without control characters, at most <paramref name="max"/> characters, never cut through a surrogate pair.</summary>
    public static string Cut(string? text, int max)
    {
        var clean = Clean(text);
        if (clean.Length <= max)
        {
            return clean;
        }

        var end = char.IsHighSurrogate(clean[max - 2]) ? max - 2 : max - 1;
        return clean[..end] + "…";
    }

    /// <summary>The first line that has text, at most <paramref name="max"/> characters.</summary>
    public static string FirstLine(string? text, int max)
        => Cut(Clean(text).Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0), max).Replace('\t', ' ');

    private static string Clean(string? text)
    {
        var clean = new StringBuilder();
        foreach (var c in (text ?? "").ReplaceLineEndings("\n"))
        {
            if (c is '\n' or '\t' || !char.IsControl(c))
            {
                clean.Append(c);
            }
        }

        return clean.ToString().Trim();
    }
}
