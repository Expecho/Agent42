namespace Agent42.Agents;

/// <summary>The kinds of widget a canvas can hold. The wire name is the lowercase enum name.</summary>
public enum CanvasWidgetKind
{
    Markdown,
    Text,
    Status,
    Url,
    Table,
    Chart,
    Diagram,
    Image,
    Html,
    Metric,
    Checklist,
    Log,
    Code,
    Map,
    Question,
}

/// <summary>Parsing, wire names and default sizes for <see cref="CanvasWidgetKind"/>.</summary>
public static class CanvasWidgetKinds
{
    /// <summary>Every kind, in the order the tool descriptions list them.</summary>
    public static IReadOnlyList<CanvasWidgetKind> All { get; } = Enum.GetValues<CanvasWidgetKind>();

    /// <summary>The comma-separated wire names, for refusal messages.</summary>
    public static string NameList { get; } = string.Join(", ", Enum.GetValues<CanvasWidgetKind>().Select(Name));

    /// <summary>The wire name (lowercase) of a kind, e.g. <c>markdown</c>.</summary>
    public static string Name(CanvasWidgetKind kind) => kind.ToString().ToLowerInvariant();

    /// <summary>
    /// Parses a wire name, case-insensitively and ignoring surrounding whitespace. A numeric string is NOT a
    /// kind (<c>Enum.TryParse</c> would accept "3").
    /// </summary>
    public static bool TryParse(string? value, out CanvasWidgetKind kind)
    {
        kind = default;
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || char.IsDigit(trimmed[0]) || trimmed[0] == '-')
        {
            return false;
        }

        return Enum.TryParse(trimmed, ignoreCase: true, out kind) && Enum.IsDefined(kind);
    }

    /// <summary>
    /// False for a kind that keeps no revisions (a log: it is rewritten by every append, a history of it would be a copy per line).
    /// The grain orphans the superseded blob for such a kind instead of retaining it. Takes the stored wire name; an unknown name
    /// keeps history like any other.
    /// </summary>
    public static bool KeepsHistory(string kindName)
        => !(TryParse(kindName, out var kind) && kind is CanvasWidgetKind.Log or CanvasWidgetKind.Question);

    /// <summary>The default (width, height) in grid units, used when the caller gives none.</summary>
    public static (int W, int H) DefaultSize(CanvasWidgetKind kind) => kind switch
    {
        CanvasWidgetKind.Markdown => (6, 6),
        CanvasWidgetKind.Text => (4, 3),
        CanvasWidgetKind.Status => (3, 2),
        CanvasWidgetKind.Url => (4, 2),
        CanvasWidgetKind.Table => (8, 6),
        CanvasWidgetKind.Chart => (6, 6),
        CanvasWidgetKind.Diagram => (6, 8),
        CanvasWidgetKind.Image => (6, 6),
        CanvasWidgetKind.Html => (6, 8),
        CanvasWidgetKind.Metric => (3, 2),
        CanvasWidgetKind.Checklist => (4, 5),
        CanvasWidgetKind.Log => (6, 5),
        CanvasWidgetKind.Code => (6, 6),
        CanvasWidgetKind.Map => (6, 6),
        CanvasWidgetKind.Question => (4, 4),
        _ => (4, 4),
    };
}
