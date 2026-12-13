namespace Agent42.Agents;

/// <summary>
/// One widget on a canvas: metadata only. The content lives in Blob at <see cref="ContentBlobKey"/>. A class with
/// property initialisers and trailing <c>[Id(n)]</c>, never a positional record (a member a Cosmos document lacks
/// would bind to null). <see cref="Kind"/> and <see cref="AuthorKind"/> are stored by NAME so reordering an enum
/// can never re-label stored widgets.
/// </summary>
[GenerateSerializer]
[Alias("Agent42.Agents.CanvasWidgetRecord")]
public sealed class CanvasWidgetRecord
{
    [Id(0)]
    public string Id { get; set; } = "";

    /// <summary>The wire name of a <see cref="CanvasWidgetKind"/> (<see cref="CanvasWidgetKinds.Name"/>).</summary>
    [Id(1)]
    public string Kind { get; set; } = "";

    [Id(2)]
    public string AuthorId { get; set; } = "";

    /// <summary>The author's name at write time (a snapshot: a renamed or deleted agent does not rewrite history).</summary>
    [Id(3)]
    public string AuthorName { get; set; } = "";

    /// <summary>The name of a <see cref="CanvasAuthorKind"/>.</summary>
    [Id(4)]
    public string AuthorKind { get; set; } = "";

    [Id(5)]
    public string Title { get; set; } = "";

    [Id(6)]
    public int X { get; set; }

    [Id(7)]
    public int Y { get; set; }

    [Id(8)]
    public int W { get; set; }

    [Id(9)]
    public int H { get; set; }

    [Id(10)]
    public int Z { get; set; }

    /// <summary>Content revision, starting at 1: it is the last segment of <see cref="ContentBlobKey"/>.</summary>
    [Id(11)]
    public int Rev { get; set; }

    [Id(12)]
    public string ContentBlobKey { get; set; } = "";

    [Id(13)]
    public int ContentBytes { get; set; }

    /// <summary>The author as the in-flight value; an unrecognised stored kind reads as <see cref="CanvasAuthorKind.Agent"/>.</summary>
    public CanvasAuthor Author
        => new(AuthorId, AuthorName, Enum.TryParse<CanvasAuthorKind>(AuthorKind, out var kind) ? kind : CanvasAuthorKind.Agent);

    /// <summary>Copies the author into the three flat fields.</summary>
    public void SetAuthor(CanvasAuthor author)
    {
        AuthorId = author.Id;
        AuthorName = author.Name;
        AuthorKind = author.Kind.ToString();
    }
}

/// <summary>A read of one canvas. <see cref="Exists"/> is false for a canvas never created (or deleted).</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.CanvasSnapshot")]
public sealed class CanvasSnapshot
{
    [Id(0)]
    public bool Exists { get; set; }

    [Id(1)]
    public string Title { get; set; } = "";

    [Id(2)]
    public DateTimeOffset Created { get; set; }

    /// <summary>Bumped by every write, so a client or the SSE hub can order events.</summary>
    [Id(3)]
    public int Rev { get; set; }

    /// <summary>Insertion order.</summary>
    [Id(4)]
    public List<CanvasWidgetRecord> Widgets { get; set; } = [];

    /// <summary>The last committed write (<see cref="CanvasState.LastWriteUtc"/>); default means unknown (a canvas from before the field).</summary>
    [Id(5)]
    public DateTimeOffset LastWriteUtc { get; set; }
}

/// <summary>What a grain write did.</summary>
public enum CanvasWriteStatus
{
    Ok,
    NotFound,

    /// <summary>The widget's revision moved since the caller read it (or the widget id is already taken).</summary>
    Conflict,

    /// <summary><see cref="CanvasLimits.MaxWidgetsPerCanvas"/> reached.</summary>
    WidgetLimit,

    /// <summary><see cref="CanvasLimits.MaxTotalBlobBytesPerCanvas"/> would be exceeded.</summary>
    BytesLimit,

    /// <summary>A position or size outside the grid.</summary>
    Invalid,
}

/// <summary>The outcome of a grain write. Nothing changed unless <see cref="Status"/> is <see cref="CanvasWriteStatus.Ok"/>.</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.CanvasWriteResult")]
public sealed class CanvasWriteResult
{
    [Id(0)]
    public CanvasWriteStatus Status { get; set; }

    /// <summary>The canvas revision after the write.</summary>
    [Id(1)]
    public int CanvasRev { get; set; }

    /// <summary>The widget as stored after the write (null for a remove, a delete or a refusal).</summary>
    [Id(2)]
    public CanvasWidgetRecord? Widget { get; set; }

    /// <summary>Blob keys the write orphaned (a superseded version, a removed widget, a deleted canvas), for the caller to delete.</summary>
    [Id(3)]
    public List<string> OrphanedBlobKeys { get; set; } = [];

    public bool Ok => Status == CanvasWriteStatus.Ok;
}

/// <summary>An update to a widget's content and/or title. Null members are left alone.</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.CanvasWidgetUpdate")]
public sealed class CanvasWidgetUpdate
{
    /// <summary>The revision the caller read. A mismatch is a <see cref="CanvasWriteStatus.Conflict"/>; null skips the check.</summary>
    [Id(0)]
    public int? ExpectedRev { get; set; }

    [Id(1)]
    public string? Title { get; set; }

    /// <summary>The new content's blob (already written). Setting it bumps the widget's <see cref="CanvasWidgetRecord.Rev"/>.</summary>
    [Id(2)]
    public string? ContentBlobKey { get; set; }

    [Id(3)]
    public int ContentBytes { get; set; }
}

/// <summary>A move, resize and/or restack. Null members are left alone.</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.CanvasPlacement")]
public sealed class CanvasPlacement
{
    [Id(0)]
    public int? X { get; set; }

    [Id(1)]
    public int? Y { get; set; }

    [Id(2)]
    public int? W { get; set; }

    [Id(3)]
    public int? H { get; set; }

    [Id(4)]
    public int? Z { get; set; }
}
