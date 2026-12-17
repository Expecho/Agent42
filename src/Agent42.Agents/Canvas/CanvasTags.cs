namespace Agent42.Agents;

/// <summary>
/// Widget tags (ADR 0166 amendment). Tags are untrusted agent text: this is the one place they are normalised, and
/// over-cap or odd input is REFUSED, never truncated (the <see cref="CanvasLimits"/> discipline). Order is kept, and the
/// first tag is the primary one that group-by-tag files a widget under.
/// </summary>
public static class CanvasTags
{
    /// <summary>
    /// Trims, lower-cases (invariant), turns runs of whitespace into <c>-</c>, drops empties and later duplicates. Returns the
    /// list, or <c>null</c> with a model-readable <paramref name="refusal"/> (apostrophe-free) when there are too many tags, a
    /// tag is too long, or one holds a character outside letters, digits and <c>- _ . : /</c>. A null input is an empty list.
    /// </summary>
    public static List<string>? Normalize(IEnumerable<string>? raw, out string? refusal)
    {
        refusal = null;
        var result = new List<string>();
        foreach (var item in raw ?? [])
        {
            var tag = Clean(item);
            if (tag.Length == 0 || result.Contains(tag, StringComparer.Ordinal))
            {
                continue;
            }

            refusal = Check(tag, result.Count);
            if (refusal is not null)
            {
                return null;
            }

            result.Add(tag);
        }

        return result;
    }

    private static string? Check(string tag, int countSoFar)
    {
        if (countSoFar >= CanvasLimits.MaxTagsPerWidget)
        {
            return $"A widget takes at most {CanvasLimits.MaxTagsPerWidget} tags.";
        }

        if (tag.Length > CanvasLimits.MaxTagChars)
        {
            return $"A tag is at most {CanvasLimits.MaxTagChars} characters.";
        }

        return tag.All(IsAllowed)
            ? null
            : "A tag may hold only letters, digits and - _ . : / (spaces become -).";
    }

    private static bool IsAllowed(char c) => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/';

    private static string Clean(string? item)
    {
        var chars = new List<char>();
        var inSpace = false;
        foreach (var c in (item ?? "").Trim().ToLowerInvariant())
        {
            if (char.IsWhiteSpace(c))
            {
                inSpace = true;
                continue;
            }

            if (inSpace)
            {
                chars.Add('-');
                inSpace = false;
            }

            chars.Add(c);
        }

        return new string([.. chars]);
    }
}
