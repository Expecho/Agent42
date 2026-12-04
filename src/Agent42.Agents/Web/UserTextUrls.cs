using System.Text.RegularExpressions;

namespace Agent42.Agents;

/// <summary>
/// Finds the URLs a USER wrote in free text (ADR 0011, ADR 0160): shared by the chat's <c>WebTools.RememberFromUserText</c> and
/// the fleet's task-request allowlist, so the one rule lives in one place. A bare hostname ("have a look at wikipedia.org")
/// yields only that site's HOMEPAGE, never an arbitrary path, so a user mentioning a domain can't be turned into permission
/// to send data to it in a query string. It only parses: which call sites may feed an allowlist is each caller's business.
/// </summary>
public static partial class UserTextUrls
{
    /// <summary>Every absolute http(s) URL in <paramref name="text"/>, a scheme-less hostname turned into <c>https://host</c>.</summary>
    public static IEnumerable<Uri> Extract(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            yield break;
        }

        foreach (Match match in UrlPattern().Matches(text))
        {
            var scheme = match.Groups["scheme"].Success ? "" : "https://";
            if (Uri.TryCreate(scheme + match.Value, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                yield return uri;
            }
        }
    }

    // Matches a URL in user prose, with or without a scheme: "https://example.com/post?a=b" keeps its
    // path and query, and a bare "wikipedia.org" matches as a host (the caller turns that into the
    // homepage only). Over-matching (e.g. "notes.txt") is harmless — an unresolvable host simply fails
    // to fetch; under-matching would silently refuse a link the user actually pasted.
    [GeneratedRegex(
        @"\b(?<scheme>https?://)?(?:[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\.)+[a-z]{2,}(?::\d+)?(?:/[^\s]*)?",
        RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();
}
