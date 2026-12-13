namespace Agent42.Agents;

/// <summary>
/// The text shape of a <c>log</c> widget (ADR 0166 amendment): one entry per line. Pure helpers shared by the validator and the
/// service so both count lines and bytes the same way.
/// </summary>
public static class CanvasLogText
{
    /// <summary>Line endings become <c>\n</c> (<c>\r\n</c> and a lone <c>\r</c>), so a <c>\r</c> never counts toward a line cap.</summary>
    public static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    /// <summary>The entries of normalised text: split on <c>\n</c>, one trailing newline ignored. Empty text has no lines.</summary>
    public static string[] Lines(string text)
    {
        if (text.Length == 0)
        {
            return [];
        }

        var lines = text.Split('\n');
        return lines[^1].Length == 0 ? lines[..^1] : lines;
    }
}
