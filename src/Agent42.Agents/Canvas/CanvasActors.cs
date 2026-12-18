namespace Agent42.Agents;

/// <summary>
/// A canvas sub-actor (ADR 0166 amendment): an optional display label an agent gives itself under its key, so a session with
/// subagents (or several terminals on one key) shows as several avatars in the office and badges on <c>/canvas/</c>. It is
/// <b>never a principal</b>: access, ownership, rate limits and answer binding key off the key's agent id only. The label is untrusted
/// agent text, so this is the one place it is normalised, and odd input is REFUSED, never truncated (the <see cref="CanvasTags"/> discipline).
/// </summary>
public static class CanvasActors
{
    /// <summary>The longest label, in characters.</summary>
    public const int MaxChars = 24;

    /// <summary>The request header that sets the default actor of a whole connection; a per-call argument wins.</summary>
    public const string HeaderName = "X-Canvas-Actor";

    /// <summary>
    /// Trims and collapses inner whitespace. Returns the label (empty for null or blank, meaning "no actor"), or <c>null</c> with a
    /// model-readable <paramref name="refusal"/> (apostrophe-free) when it is too long or holds a character outside letters, digits,
    /// space and <c>- _ .</c>.
    /// </summary>
    public static string? Normalize(string? raw, out string? refusal)
    {
        refusal = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "";
        }

        // Control characters (tab, newline) are refused, not folded into a space: only a plain space may separate words.
        var label = raw.Any(char.IsControl) ? raw : string.Join(' ', raw.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (label.Length > MaxChars)
        {
            refusal = $"An actor label is at most {MaxChars} characters.";
            return null;
        }

        if (label.Any(c => !(char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.')))
        {
            refusal = "An actor label holds only letters, digits, spaces and - _ .";
            return null;
        }

        return label;
    }

    /// <summary>The stable, case-insensitive form an avatar id is built from.</summary>
    public static string Key(string actor) => actor.ToLowerInvariant();
}
