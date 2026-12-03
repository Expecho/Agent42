namespace Agent42.Agents;

/// <summary>
/// Fixed constants of the Gmail follow-up watches (ADR 0162), the shape of <see cref="SchedulingLimits"/>: not per-user
/// and not operator config.
/// </summary>
public static class MailWatchLimits
{
    /// <summary>The reserved reminder name. <c>schedule_prompt</c> refuses it and cancel-all keeps it.</summary>
    public const string ReminderName = "__mailwatch";

    /// <summary>The Orleans period of the poll tick, in hours. Also the floor of a watch's own cadence.</summary>
    public const int TickPeriodHours = 4;

    public const int DefaultCheckEveryMinutes = TickPeriodHours * 60;

    public const int MinCheckEveryMinutes = TickPeriodHours * 60;

    public const int MaxCheckEveryMinutes = 1440;

    public const int DefaultExpiresInDays = 7;

    public const int MaxExpiresInDays = 30;

    public const int MaxWatchesPerConversation = 5;

    public const int MaxTurnsPerWatch = 20;

    /// <summary>Turns across every watch of one conversation; the oldest-created watches end first.</summary>
    public const int MaxTurnsPerConversation = 30;

    /// <summary>The total time one tick may spend polling, in seconds.</summary>
    public const int TickBudgetSeconds = 45;

    public const int MaxWatchesPerTick = 3;

    /// <summary>Message ids remembered per watch; the oldest are dropped.</summary>
    public const int SeenIdsCap = 100;

    public const int PromptCharsCap = 8000;

    /// <summary>Consecutive failed polls before the user is told, once.</summary>
    public const int FailureNotifyAfter = 2;

    public const int MaxReadEmailCallsPerTick = 10;

    /// <summary>The most hits <c>search_email</c> returns; a full, all-new page means there may be more.</summary>
    public const int SearchPageSize = 10;

    public const string ReadThreadTool = "read_thread";

    public const string ReadEmailTool = "read_email";

    public const string SearchEmailTool = "search_email";

    public const string ListLabelsTool = "list_labels";

    public const string DraftEmailTool = "draft_email";

    /// <summary>A server is Gmail-shaped when it exposes both of these (the offering condition of the watch tools).</summary>
    public static readonly IReadOnlyList<string> RequiredServerTools = [ReadThreadTool, SearchEmailTool];

    /// <summary>
    /// The tools a mail-watch turn may run (D2): the watched server's reading tools and <c>draft_email</c>, plus
    /// <c>get_date</c>. Everything else is refused in code. Only a Gmail-shaped server's tools of these names count.
    /// </summary>
    public static readonly IReadOnlySet<string> DraftOnlyMcpTools = new HashSet<string>(StringComparer.Ordinal)
    {
        ReadThreadTool, ReadEmailTool, SearchEmailTool, ListLabelsTool, DraftEmailTool,
    };

    public const string GetDateTool = "get_date";

    /// <summary>What a refused tool returns in a mail-watch turn.</summary>
    public const string DraftOnlyNotice =
        "Not available in a mail-watch turn: this turn may only read the watched mailbox and draft a reply. Nothing is sent.";
}
