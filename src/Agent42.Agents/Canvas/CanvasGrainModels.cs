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

    /// <summary>
    /// When the current content was written. Trailing field, default means unknown (a widget stored before history existed); it
    /// becomes the <see cref="CanvasRevisionRecord.WhenUtc"/> of the revision this content turns into when it is superseded.
    /// </summary>
    [Id(14)]
    public DateTimeOffset ContentWhenUtc { get; set; }

    /// <summary>
    /// The superseded contents still kept (ADR 0166 amendment, history), OLDEST first, at most
    /// <see cref="CanvasLimits.MaxRevisionsPerWidget"/> - 1 of them. A <see cref="List{T}"/>, never an <c>IReadOnlyList</c>.
    /// </summary>
    [Id(15)]
    public List<CanvasRevisionRecord> Revisions { get; set; } = [];

    /// <summary>
    /// The owner's answer to a <c>question</c> widget, in canonical JSON (<see cref="CanvasQuestionSpec.TryCanonicalAnswer"/>); empty when
    /// unanswered. Metadata of the grain, not content (ADR 0168). Trailing fields <c>16..20</c> all default to "nothing": no bool, no
    /// collection, so a document stored before them reads as an open, unexpiring non-question.
    /// </summary>
    [Id(16)]
    public string Answer { get; set; } = "";

    /// <summary>When the question was answered or declined; default means never.</summary>
    [Id(17)]
    public DateTimeOffset AnsweredUtc { get; set; }

    /// <summary>When the question expires, stamped at creation from <c>expiresInMinutes</c> and never moved; default means it does not (not a question).</summary>
    [Id(18)]
    public DateTimeOffset ExpiresUtc { get; set; }

    /// <summary>"" while open (or expired, which is derived from <see cref="ExpiresUtc"/>), else <c>answered</c> or <c>declined</c>.</summary>
    [Id(19)]
    public string QuestionState { get; set; } = "";

    /// <summary>The widget <see cref="Rev"/> the answer was given for (the prompt the owner actually saw); 0 while unanswered.</summary>
    [Id(20)]
    public int AnsweredRev { get; set; }

    /// <summary>
    /// Opt-in sliding lifetime in hours (ADR 0166 amendment, widget expiry): 0, the default of every widget old and new, means it is
    /// never removed. NOT <see cref="ExpiresUtc"/>, which is a <c>question</c>'s answer deadline and leaves the widget standing.
    /// </summary>
    [Id(21)]
    public int ExpireAfterHours { get; set; }

    /// <summary>
    /// When the widget-expiry sweep removes this widget: stamped to now + <see cref="ExpireAfterHours"/> by every content write and by
    /// setting the TTL. <c>default</c> (never <c>MinValue</c>) means no deadline.
    /// </summary>
    [Id(22)]
    public DateTimeOffset RemoveAfterUtc { get; set; }

    /// <summary>When the widget was added (ADR 0166 amendment, tags and times); <c>default</c> for a widget stored before this field, which the API sends as absent.</summary>
    [Id(23)]
    public DateTimeOffset CreatedUtc { get; set; }

    /// <summary>Optional labels, already normalised by <see cref="CanvasTags.Normalize"/>; the first is the primary one (group by tag). A <c>List</c>, never a collection expression into <c>IReadOnlyList</c> grain state.</summary>
    [Id(24)]
    public List<string> Tags { get; set; } = [];

    /// <summary>True while the owner has set the tags: an agent or chat tag write is refused until the owner clears every tag (owner wins).</summary>
    [Id(25)]
    public bool TagsOwnerSet { get; set; }

    /// <summary>
    /// The creator's display-only sub-actor under the key (ADR 0166 amendment); empty when none. Stamped once at creation like <see cref="AuthorName"/>,
    /// cleared when the owner restores a revision (the owner becomes the author). Never read by an access or ownership check.
    /// </summary>
    [Id(26)]
    public string Actor { get; set; } = "";

    /// <summary>Blob bytes this widget holds: the current content plus every retained revision (a method, so it is not serialised).</summary>
    public long StoredBytes() => ContentBytes + Revisions.Sum(r => (long)r.ContentBytes);

    /// <summary>The author as the in-flight value; an unrecognised stored kind reads as <see cref="CanvasAuthorKind.Agent"/>.</summary>
    public CanvasAuthor Author
        => new(AuthorId, AuthorName, Enum.TryParse<CanvasAuthorKind>(AuthorKind, out var kind) ? kind : CanvasAuthorKind.Agent, Actor.Length == 0 ? null : Actor);

    /// <summary>Copies the author into the three flat fields.</summary>
    public void SetAuthor(CanvasAuthor author)
    {
        AuthorId = author.Id;
        AuthorName = author.Name;
        AuthorKind = author.Kind.ToString();
        Actor = author.Actor ?? "";
    }
}

/// <summary>
/// One retained, superseded content of a widget (ADR 0166 amendment, history). Metadata only: the content stays in Blob at
/// <see cref="ContentBlobKey"/>. The author is a snapshot of who wrote THAT content. A class with trailing <c>[Id(n)]</c>.
/// </summary>
[GenerateSerializer]
[Alias("Agent42.Agents.CanvasRevisionRecord")]
public sealed class CanvasRevisionRecord
{
    /// <summary>The content revision (<see cref="CanvasWidgetRecord.Rev"/> at the time).</summary>
    [Id(0)]
    public int Rev { get; set; }

    [Id(1)]
    public string ContentBlobKey { get; set; } = "";

    [Id(2)]
    public int ContentBytes { get; set; }

    [Id(3)]
    public string AuthorId { get; set; } = "";

    [Id(4)]
    public string AuthorName { get; set; } = "";

    /// <summary>The name of a <see cref="CanvasAuthorKind"/>.</summary>
    [Id(5)]
    public string AuthorKind { get; set; } = "";

    /// <summary>When this content was written; default means unknown.</summary>
    [Id(6)]
    public DateTimeOffset WhenUtc { get; set; }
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

    /// <summary>A position or size outside the limits.</summary>
    Invalid,

    /// <summary>The question already holds a different answer (or a decline): its content and its answer are final.</summary>
    Answered,

    /// <summary>The question has expired and cannot be answered or revived.</summary>
    Expired,

    /// <summary><see cref="CanvasLimits.MaxOpenQuestionsPerCanvas"/> reached.</summary>
    QuestionLimit,

    /// <summary>The owner set this widget's tags, so an agent or chat tag write is refused until the owner clears them (ADR 0166 amendment, tags).</summary>
    TagsLocked,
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

    /// <summary>
    /// The net change of the canvas's stored blob bytes this write made (current contents plus retained revisions): what the
    /// per-user counter must move by. Negative when a prune or a removal freed more than was added.
    /// </summary>
    [Id(4)]
    public long BytesDelta { get; set; }

    /// <summary>
    /// The earliest <see cref="CanvasWidgetRecord.RemoveAfterUtc"/> on the canvas after this write; default means no widget carries a
    /// deadline. The service tells the index row, which decides which canvases the expiry sweep visits.
    /// </summary>
    [Id(5)]
    public DateTimeOffset NextWidgetExpiryUtc { get; set; }

    /// <summary>The widgets an expiry write removed (<see cref="ICanvasGrain.ExpireWidgetsAsync"/>), in canvas order.</summary>
    [Id(6)]
    public List<string> RemovedWidgetIds { get; set; } = [];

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

    /// <summary>
    /// A new author for the widget (a restore: the owner takes the widget over). Null leaves the author alone; the other two are
    /// read only when this is set. The superseded content keeps the author it had (its retained revision snapshots it first).
    /// </summary>
    [Id(4)]
    public string? AuthorId { get; set; }

    [Id(5)]
    public string? AuthorName { get; set; }

    [Id(6)]
    public string? AuthorKind { get; set; }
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
