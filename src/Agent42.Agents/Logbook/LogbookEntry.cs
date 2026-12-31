namespace Agent42.Agents;

/// <summary>One link of a logbook entry: an https address or a path on this site.</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.LogbookLink")]
public sealed record LogbookLink(
    [property: Id(0)] string Label,
    [property: Id(1)] string Url);

/// <summary>One stored piece of delegated work (ADR 0185). It holds content, so it is shown to its owner only and never put on an office signal.</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.LogbookEntry")]
public sealed record LogbookEntry
{
    /// <summary><c>{yyyyMM}-{32 hex}</c>: the month names the shard, the hex is a hash of the source key.</summary>
    [Id(0)]
    public string Id { get; init; } = "";

    /// <summary>One of <see cref="LogbookKinds"/>.</summary>
    [Id(1)]
    public string Kind { get; init; } = "";

    [Id(2)]
    public string AuthorId { get; init; } = "";

    [Id(3)]
    public string Author { get; init; } = "";

    /// <summary>A display label under a canvas key, never a principal (ADR 0166).</summary>
    [Id(4)]
    public string? Actor { get; init; }

    [Id(5)]
    public string Title { get; init; } = "";

    /// <summary>Markdown source, shown as text.</summary>
    [Id(6)]
    public string Summary { get; init; } = "";

    /// <summary>One of <see cref="LogbookOutcomes"/>.</summary>
    [Id(7)]
    public string Outcome { get; init; } = "";

    [Id(8)]
    public string? Project { get; init; }

    [Id(9)]
    public List<LogbookLink> Links { get; init; } = [];

    /// <summary>The conversation whose deletion removes this entry. Null for a fleet task.</summary>
    [Id(10)]
    public string? SourceConversationId { get; init; }

    /// <summary>The fleet task whose deletion removes this entry.</summary>
    [Id(11)]
    public string? SourceTaskId { get; init; }

    [Id(12)]
    public DateTimeOffset StartedAt { get; init; }

    [Id(13)]
    public DateTimeOffset FinishedAt { get; init; }

    /// <summary>How many runs of one day this entry stands for.</summary>
    [Id(14)]
    public int Runs { get; init; } = 1;
}

/// <summary>What kind of work an entry stands for.</summary>
public static class LogbookKinds
{
    public const string Fleet = "fleet";
    public const string Background = "background";
    public const string Reminder = "reminder";
    public const string Mail = "mail";
    public const string Api = "api";
    public const string Chat = "chat";
    public const string Agent = "agent";
    public const string Session = "session";
}

/// <summary>How the work ended.</summary>
public static class LogbookOutcomes
{
    public const string Done = "done";
    public const string Partial = "partial";
    public const string Failed = "failed";
    public const string Stopped = "stopped";
    public const string Interrupted = "interrupted";

    /// <summary>A session that ended without saying what came out of it.</summary>
    public const string Unreported = "unreported";
}
