using System.Globalization;
using System.Text;

namespace Agent42.Backend;

/// <summary>
/// The readable part of a share link, <c>/shared/{slug}/#token</c>. The slug is a lossy snapshot of the conversation
/// title taken when the link is read or minted. It exists only so a link-preview crawler (which never sees the URL
/// fragment that holds the token, ADR 0035) has a title to show. It is never a credential and is never looked up.
/// </summary>
public static class ShareSlug
{
    public const int MaxLength = 60;

    /// <summary>The only shape <see cref="ToTitle"/> accepts.</summary>
    public const string Pattern = "^[a-z0-9]+(-[a-z0-9]+)*$";

    /// <summary>Lower-case ASCII words joined by hyphens, at most <see cref="MaxLength"/> characters, or null when the title has no usable letters.</summary>
    public static string? From(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var sb = new StringBuilder();
        foreach (var ch in title.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
            else if (sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }
        }

        var slug = sb.ToString().Trim('-');
        if (slug.Length > MaxLength)
        {
            slug = slug[..MaxLength];
            var cut = slug.LastIndexOf('-');
            slug = (cut > MaxLength / 2 ? slug[..cut] : slug).Trim('-');
        }

        return slug.Length == 0 ? null : slug;
    }

    /// <summary>A display title from a slug ("my-chat-about-x" becomes "My chat about x"), or null when the slug is not a valid slug.</summary>
    public static string? ToTitle(string? slug)
    {
        if (string.IsNullOrEmpty(slug) || slug.Length > MaxLength || !System.Text.RegularExpressions.Regex.IsMatch(slug, Pattern, System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1)))
        {
            return null;
        }

        var words = slug.Replace('-', ' ');
        return char.ToUpperInvariant(words[0]) + words[1..];
    }
}
