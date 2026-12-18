namespace Agent42.Agents;

/// <summary>
/// The caps the canvas runs inside. Same discipline as <see cref="ArtifactLimits"/>: over-cap content is
/// REFUSED, never truncated (a truncated table or chart is silently wrong).
///
/// <para><b>2 MB Cosmos item arithmetic (gotchas, the "agent-state" item limit).</b> Canvas grain state holds
/// metadata only; widget content lives in Blob. A widget record (id, kind, author id + name snapshot, title
/// up to 100 chars, x/y/w/h/z, rev, blob key, byte count) serialises to under 1 KB even with the Newtonsoft
/// <c>$type</c> discriminators (up to <see cref="MaxTagsPerWidget"/> x <see cref="MaxTagChars"/> tag characters add about 0.3 KB), so a canvas grain at <see cref="MaxWidgetsPerCanvas"/> = 100 is about 100 KB.
/// The per-user index lists <see cref="MaxCanvasesPerUser"/> = 50 entries of about 0.5 KB (about 25 KB) and the
/// agent registry <see cref="MaxAgentsPerUser"/> = 20 entries of about 0.5 KB (about 10 KB). Every one is more
/// than an order of magnitude under 2 MB. Content never enters grain state, so the content caps do not count
/// against it.</para>
/// </summary>
public static class CanvasLimits
{
    /// <summary>Canvases one user may own. A personal board set, not a document store.</summary>
    public const int MaxCanvasesPerUser = 50;

    /// <summary>Canvas agents (named MCP keys) one user may mint. Each is one grain-state entry plus one key hash.</summary>
    public const int MaxAgentsPerUser = 20;

    /// <summary>Widgets on one canvas. 100 widgets keep the grain around 100 KB (see the type comment).</summary>
    public const int MaxWidgetsPerCanvas = 100;

    /// <summary>Maximum widget content, in UTF-8 bytes. Reuses the artifact cap so one html page fits both.</summary>
    public const int MaxContentBytes = ArtifactLimits.MaxContentBytes;

    /// <summary>Text widget cap, in UTF-8 bytes: a note or caption, not a document (markdown is for those).</summary>
    public const int MaxTextBytes = 8 * 1024;

    /// <summary>Mermaid source cap, in UTF-8 bytes. Larger diagrams are unreadable on a dashboard tile anyway.</summary>
    public const int MaxDiagramBytes = 20 * 1024;

    /// <summary>Uploaded image cap, in bytes (enforced by the blob-upload path; a dashboard tile needs no more).</summary>
    public const int MaxImageBytes = 1024 * 1024;

    /// <summary>
    /// Chart config cap in characters. Mirrors <c>MAX_CHART_SOURCE</c> in <c>wwwroot/shared/lib/richtext.js</c>.
    /// The 64 KB byte cap on all content is tighter, so it bites first; the constant keeps the two in step.
    /// </summary>
    public const int MaxChartChars = 100_000;

    /// <summary>Chart data-point cap, summed over datasets. Mirrors <c>MAX_CHART_POINTS</c> in <c>richtext.js</c>.</summary>
    public const int MaxChartPoints = 5_000;

    /// <summary>Maximum JSON nesting depth accepted for chart, table, status and image content.</summary>
    public const int MaxJsonDepth = 16;

    /// <summary>Table rows. 200 rows x 20 columns of short cells stays well inside the content cap.</summary>
    public const int MaxTableRows = 200;

    /// <summary>Table columns.</summary>
    public const int MaxTableColumns = 20;

    /// <summary>Characters in one table cell or column header.</summary>
    public const int MaxTableCellChars = 500;

    /// <summary>Widget title length, in characters. A longer title is refused.</summary>
    public const int MaxTitleLength = 100;

    /// <summary>Tags on one widget. More is refused, never cut (ADR 0166 amendment, tags).</summary>
    public const int MaxTagsPerWidget = 8;

    /// <summary>Characters in one normalised tag.</summary>
    public const int MaxTagChars = 32;

    /// <summary>Canvas title length, in characters.</summary>
    public const int MaxCanvasTitleLength = 100;

    /// <summary>URL length for url and image widgets, in characters (the common browser/proxy ceiling).</summary>
    public const int MaxUrlLength = 2048;

    /// <summary>Status label length, in characters.</summary>
    public const int MaxStatusLabelChars = 100;

    /// <summary>Metric label length, in characters.</summary>
    public const int MaxMetricLabelChars = 100;

    /// <summary>Metric value or delta as a string, in characters ("1.2 GB", "n/a").</summary>
    public const int MaxMetricValueChars = 40;

    /// <summary>Metric unit length, in characters.</summary>
    public const int MaxMetricUnitChars = 16;

    /// <summary>Metric sparkline points. 60 numbers is a minute of seconds or an hour of minutes, plenty for a tile.</summary>
    public const int MaxMetricTrendPoints = 60;

    /// <summary>Raw text of one metric number, in characters: a 60 KB digit run is not a valid number.</summary>
    public const int MaxMetricNumberChars = 32;

    /// <summary>Checklist items. 50 covers a long task plan; a longer list is a document, not a checklist.</summary>
    public const int MaxChecklistItems = 50;

    /// <summary>Checklist item text, in characters.</summary>
    public const int MaxChecklistTextChars = 200;

    /// <summary>Checklist item note, in characters.</summary>
    public const int MaxChecklistNoteChars = 200;

    /// <summary>Checklist title, in characters.</summary>
    public const int MaxChecklistTitleChars = 100;

    /// <summary>Log lines kept. 500 lines is a screenful of scrollback; an append rolls the oldest off beyond it.</summary>
    public const int MaxLogLines = 500;

    /// <summary>Characters in one log line. A longer line is refused, never cut.</summary>
    public const int MaxLogLineChars = 500;

    /// <summary>Log size, in UTF-8 bytes. Well under the global 64 KB so one append never nears it.</summary>
    public const int MaxLogBytes = 32 * 1024;

    /// <summary>Lines of code in a code widget (after normalising line endings). 2000 lines is a long file or a big diff; longer is a file, not a snippet.</summary>
    public const int MaxCodeLines = 2000;

    /// <summary>Filename caption of a code widget, in characters. Shown as a caption only.</summary>
    public const int MaxCodeFilenameChars = 200;

    /// <summary>Markers in a map widget. A Static Maps URL stays far below the 16 K limit of Google at this size.</summary>
    public const int MaxMapMarkers = 50;

    /// <summary>Points in the path of a map widget.</summary>
    public const int MaxMapPathPoints = 200;

    /// <summary>Highest Static Maps zoom level (0 is the whole world).</summary>
    public const int MaxMapZoom = 21;

    /// <summary>Map draws per user per hour for the page of the owner. Each draw is one billed Google request on the key of the user (ADR 0167).</summary>
    public const int MaxOwnerMapRendersPerHour = 120;

    /// <summary>Map draws per user per hour for share viewers, a SEPARATE budget so a link holder cannot starve the maps of the owner.</summary>
    public const int MaxShareMapRendersPerHour = 30;

    /// <summary>Prompt of a question widget, in characters (ADR 0168).</summary>
    public const int MaxQuestionPromptChars = 500;

    /// <summary>Choices of a choice question (2 to this).</summary>
    public const int MaxQuestionChoices = 6;

    /// <summary>Label of a choice, and of a select option, in characters.</summary>
    public const int MaxQuestionChoiceLabelChars = 60;

    /// <summary>Fields of a form question (1 to this).</summary>
    public const int MaxQuestionFields = 5;

    /// <summary>Label of a form field, in characters.</summary>
    public const int MaxQuestionFieldLabelChars = 80;

    /// <summary>Options of a select field (2 to this).</summary>
    public const int MaxQuestionSelectOptions = 10;

    /// <summary>One text answer, in characters.</summary>
    public const int MaxQuestionAnswerTextChars = 500;

    /// <summary>Longest an agent may ask a question stay open: 7 days. The expiry is fixed when the question is created.</summary>
    public const int MaxQuestionExpiryMinutes = 10_080;

    /// <summary>Expiry of a question that names none: 24 hours.</summary>
    public const int DefaultQuestionExpiryMinutes = 1_440;

    /// <summary>
    /// The stored answer of a question, in UTF-8 bytes. Five 500-character text fields are 2 500 characters before the JSON overhead, so
    /// 2 KB would make a valid form unsubmittable; 4 KB fits them (ASCII) and an over-cap answer is refused with a message, never cut.
    /// Grain arithmetic: the answer lives on the widget record, so at the 100-widget cap it is at most 100 x (4 KB + about 200 bytes of
    /// the other new fields) = about 420 KB on top of the canvas grain, inside the 2 MB item together with the revisions (a test in
    /// <c>CanvasHistoryTests</c> asserts the serialised worst case stays under 1 MB).
    /// </summary>
    public const int MaxQuestionAnswerBytes = 4 * 1024;

    /// <summary>Longest one canvas_get_answer call may wait, in seconds. A held MCP POST has precedent (ask_agent up to 120 s, ADR 0070; the client-tool broker 120 s, ADR 0089), but the ingress limit of THIS surface is unmeasured, so stay far under it.</summary>
    public const int MaxQuestionWaitSeconds = 30;

    /// <summary>Parked canvas_get_answer calls per agent key.</summary>
    public const int MaxQuestionWaitersPerKey = 3;

    /// <summary>Parked canvas_get_answer calls per user, all keys together.</summary>
    public const int MaxQuestionWaitersPerUser = 10;

    /// <summary>How often a parked call re-reads the grain and re-checks access even if nothing woke it: the longest an answer written on the other replica of a rollover overlap, or a revoked key, goes unseen.</summary>
    public const int QuestionWaitBackstopSeconds = 2;

    /// <summary>Open (unanswered, unexpired) questions on one canvas. Each is a prompt waiting for the owner, so it is bounded far below the widget cap.</summary>
    public const int MaxOpenQuestionsPerCanvas = 10;

    /// <summary>Status detail length, in characters.</summary>
    public const int MaxStatusDetailChars = 500;

    /// <summary>
    /// Total widget content bytes one canvas may hold in Blob: 4 MB, so even a canvas full of large widgets
    /// stays a bounded read for the owner page. Counts the latest content AND the retained revisions
    /// (<see cref="MaxRevisionsPerWidget"/>), so history takes its share of this cap, never more.
    /// </summary>
    public const long MaxTotalBlobBytesPerCanvas = 4L * 1024 * 1024;

    /// <summary>
    /// Revisions of one widget's content kept, the current one included (ADR 0166 amendment, history): the current content and at
    /// most <c>MaxRevisionsPerWidget - 1</c> superseded ones, oldest dropped first. 10 is a default, UNMEASURED.
    ///
    /// <para>Grain arithmetic: a retained revision is a <see cref="CanvasRevisionRecord"/> (rev, blob key of about 110 characters,
    /// byte count, author id and name snapshot of up to 100 characters, kind, timestamp), about 480 bytes serialised with the
    /// Cosmos JSON <c>$type</c> discriminators at its worst (measured in <c>CanvasHistoryTests</c>; typical names are far shorter,
    /// so a typical one is about 350). At 100 widgets x 9 retained x 480 B the history adds about 430 KB to a canvas grain that held
    /// 100 KB, so about 530 KB against the 2 MB item limit (a test asserts the serialised worst case stays under 1 MB). Blob arithmetic: at the 64 KB content cap that is 9 x 64 KB = 576 KB of old
    /// content per widget on top of the current 64 KB, which is why retained bytes count toward
    /// <see cref="MaxTotalBlobBytesPerCanvas"/> and the per-user cap (and why history yields to the cap, see <c>CanvasGrain</c>):
    /// a canvas of large widgets keeps fewer revisions, a canvas of small notes keeps all ten.</para>
    /// </summary>
    public const int MaxRevisionsPerWidget = 10;

    /// <summary>
    /// Total widget content bytes one USER may hold across all canvases (ADR 0166 amendment, quotas): 100 MB. The theoretical
    /// maximum is 50 canvases x 4 MB = 200 MB, so this actually bites (a user with every canvas full is refused at half). The number
    /// is a default, UNMEASURED (no production data when it was set); revisit it with the <c>canvas.cap.refused</c> numbers.
    /// </summary>
    public const long MaxTotalBytesPerUser = 100L * 1024 * 1024;

    /// <summary>
    /// Widget writes per hour per USER across all of the user's agent keys and chat authors combined (the owner is exempt). Per-key
    /// limits are 60 a minute each, so many keys multiply; this bounds the sum. A default, UNMEASURED.
    /// </summary>
    public const int MaxWritesPerHourPerUser = 600;

    /// <summary>
    /// Log appends per hour per USER (agent keys and chat authors combined, the owner is exempt): a separate budget, because a log
    /// appended once a second would burn <see cref="MaxWritesPerHourPerUser"/> in ten minutes and block every other widget write. A
    /// default, UNMEASURED.
    /// </summary>
    public const int MaxAppendsPerHourPerUser = 3600;

    /// <summary>One append call, in UTF-8 bytes. Over it is refused, never truncated: batch lines, but not without limit.</summary>
    public const int MaxLogAppendBytes = 8 * 1024;

    /// <summary>One append call, in lines.</summary>
    public const int MaxLogAppendLines = 200;

    /// <summary>Widget writes per minute per agent key. A runaway agent loop is stopped, a human-paced one is not.</summary>
    public const int MaxWritesPerMinutePerKey = 60;

    /// <summary>
    /// Snapshot polls per minute per share token (ADR 0166 MR-D). The viewer polls every 5 s (12 a minute); this leaves room for
    /// several open tabs and a reload, and stops a script hammering a public route.
    /// </summary>
    public const int MaxSharePollsPerMinutePerToken = 60;

    /// <summary>
    /// Live share streams per share token (ADR 0166 live share amendment). One per open tab: three covers a second tab and a
    /// reload whose old socket the server has not yet noticed as dead (up to one keep-alive), and no more.
    /// </summary>
    public const int MaxShareLiveStreamsPerToken = 3;

    /// <summary>Live share streams across all tokens, in this process. The route is public and unauthenticated, so the sum is bounded too.</summary>
    public const int MaxShareLiveStreamsTotal = 100;

    /// <summary>How often an open live share stream re-resolves its token, in seconds: the longest a revoke, rotate or switch change takes to end it.</summary>
    public const int ShareLiveRecheckSeconds = 5;

    /// <summary>A live share stream re-resolves its token before writing a frame unless it did so this recently, in seconds: the longest a frame can follow a revoke (bar one write in flight).</summary>
    public const int ShareLiveResolveCacheSeconds = 1;

    /// <summary>Longest a live share stream lives, in seconds, before it ends with a resnapshot and the viewer reconnects (also bounds a stalled client).</summary>
    public const int ShareLiveMaxAgeSeconds = 600;

    /// <summary>One frame write may block this long, in seconds, before the stream is dropped (a client that stops reading, the slow-loris case).</summary>
    public const int ShareLiveWriteTimeoutSeconds = 10;

    /// <summary>
    /// Flow columns: the strip automatic placement fills (columns 0..11, rows downward). Not a boundary: an explicit
    /// position may lie anywhere within <see cref="MaxCoordinate"/> (ADR 0166 amendment, infinite board).
    /// </summary>
    public const int GridColumns = 12;

    /// <summary>Maximum widget width in grid units.</summary>
    public const int MaxWidgetWidth = 60;

    /// <summary>Maximum widget height in grid units.</summary>
    public const int MaxWidgetHeight = 60;

    /// <summary>Largest absolute X or Y accepted for a position (the range is symmetric, negative allowed).</summary>
    public const int MaxCoordinate = 10_000;

    /// <summary>Live-event (SSE) subscribers per canvas.</summary>
    public const int MaxSseSubscribersPerCanvas = 20;

    /// <summary>Live-event (SSE) subscribers per user across canvases.</summary>
    public const int MaxSseSubscribersPerUser = 50;

    /// <summary>Queued events per subscriber before a slow one is dropped (it resubscribes and re-snapshots).</summary>
    public const int MaxSseQueueDepth = 256;
}
