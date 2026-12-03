namespace Agent42.Agents;

/// <summary>Calls one MCP tool of the watched server by its raw name; the result is whatever the tool returns.</summary>
public delegate Task<object?> McpToolInvoker(string toolName, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct);

/// <summary>One message a watch found that the user did not write.</summary>
public sealed record MailWatchNews(string MessageId, string From, string Date, string Subject, string Text);

/// <summary>
/// The result of polling one watch. <see cref="Watch"/> is the updated copy (seen ids, next check, failure counters);
/// <see cref="Cut"/> means the budget or token ended the poll, so <see cref="Watch"/> is the input, untouched.
/// </summary>
public sealed record MailWatchPollOutcome(
    MailWatch Watch, IReadOnlyList<MailWatchNews> News, bool MayBeMore, string? Failure, bool NotifyFailure, bool Cut);

/// <summary>
/// Polls one <see cref="MailWatch"/> through an injected tool invoker (ADR 0162). Pure: no grain, no clock, no I/O of its
/// own. Gmail offers no history or push through the MCP server, so it works by message-id diffing: news is a message id
/// the watch has not seen, minus the user's own mail (<c>SENT</c>, <c>DRAFT</c>).
/// </summary>
public static class MailWatchPoller
{
    private static readonly string[] OwnLabels = ["SENT", "DRAFT"];

    /// <summary>The query a query watch really sends: the user's, narrowed to mail after creation and not their own.</summary>
    public static string EffectiveQuery(string query, DateTimeOffset createdUtc)
        => $"{query} after:{createdUtc.ToUnixTimeSeconds()} -in:sent -in:drafts";

    /// <summary>
    /// The ids the watch must treat as already seen at creation: one call, every id it returns. A failure means the
    /// watch must not be created.
    /// </summary>
    public static async Task<GmailResult<IReadOnlyList<string>>> BaselineAsync(
        MailWatchKind kind, string? threadId, string? query, DateTimeOffset createdUtc, McpToolInvoker invoke, CancellationToken ct)
    {
        try
        {
            if (kind == MailWatchKind.Thread)
            {
                var thread = GmailToolResults.ParseThread(await invoke(
                    MailWatchLimits.ReadThreadTool, new Dictionary<string, object?> { ["threadId"] = threadId }, ct));
                return thread.Ok
                    ? GmailResult<IReadOnlyList<string>>.Success([.. thread.Value!.Select(m => m.Id)])
                    : GmailResult<IReadOnlyList<string>>.Fail(thread.Failure!);
            }

            var search = GmailToolResults.ParseSearch(await invoke(MailWatchLimits.SearchEmailTool, SearchArgs(query!, createdUtc), ct));
            return search.Ok
                ? GmailResult<IReadOnlyList<string>>.Success([.. search.Value!.Select(h => h.Id)])
                : GmailResult<IReadOnlyList<string>>.Fail(search.Failure!);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return GmailResult<IReadOnlyList<string>>.Fail(ex.Message);
        }
    }

    public static async Task<MailWatchPollOutcome> PollAsync(MailWatch watch, McpToolInvoker invoke, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            var found = watch.Kind == MailWatchKind.Thread
                ? await PollThreadAsync(watch, invoke, ct)
                : await PollQueryAsync(watch, invoke, ct);
            return found.Failure is null ? Succeeded(watch, found, now) : Failed(watch, found.Failure, now);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new MailWatchPollOutcome(watch, [], false, null, false, Cut: true);
        }
        catch (Exception ex)
        {
            return Failed(watch, ex.Message, now);
        }
    }

    private sealed record Found(List<MailWatchNews> News, List<string> Consumed, bool MayBeMore, string? Failure);

    private static async Task<Found> PollThreadAsync(MailWatch watch, McpToolInvoker invoke, CancellationToken ct)
    {
        var thread = GmailToolResults.ParseThread(await invoke(
            MailWatchLimits.ReadThreadTool, new Dictionary<string, object?> { ["threadId"] = watch.ThreadId }, ct));
        if (!thread.Ok)
        {
            return new Found([], [], false, thread.Failure);
        }

        var seen = watch.SeenMessageIds.ToHashSet(StringComparer.Ordinal);
        var news = new List<MailWatchNews>();
        var consumed = new List<string>();
        var reads = 0;
        foreach (var candidate in thread.Value!.Where(m => !seen.Contains(m.Id)))
        {
            if (reads++ >= MailWatchLimits.MaxReadEmailCallsPerTick)
            {
                break; // left unseen: the next poll picks it up
            }

            var email = GmailToolResults.ParseEmail(await invoke(
                MailWatchLimits.ReadEmailTool, new Dictionary<string, object?> { ["messageId"] = candidate.Id }, ct));
            if (!email.Ok)
            {
                return new Found([], [], false, email.Failure);
            }

            consumed.Add(candidate.Id);
            if (!email.Value!.Labels.Any(l => OwnLabels.Contains(l, StringComparer.OrdinalIgnoreCase)))
            {
                var m = email.Value;
                news.Add(new MailWatchNews(m.Id, m.From, m.Date, m.Subject, m.Body));
            }
        }

        return new Found(news, consumed, false, null);
    }

    private static async Task<Found> PollQueryAsync(MailWatch watch, McpToolInvoker invoke, CancellationToken ct)
    {
        var search = GmailToolResults.ParseSearch(await invoke(
            MailWatchLimits.SearchEmailTool, SearchArgs(watch.Query ?? "", watch.CreatedUtc), ct));
        if (!search.Ok)
        {
            return new Found([], [], false, search.Failure);
        }

        var seen = watch.SeenMessageIds.ToHashSet(StringComparer.Ordinal);
        var fresh = search.Value!.Where(h => !seen.Contains(h.Id)).ToList();
        var news = fresh.Select(h => new MailWatchNews(h.Id, h.From, h.Date, h.Subject, h.Snippet)).ToList();
        var mayBeMore = search.Value!.Count >= MailWatchLimits.SearchPageSize && fresh.Count == search.Value!.Count;
        return new Found(news, [.. fresh.Select(h => h.Id)], mayBeMore, null);
    }

    private static Dictionary<string, object?> SearchArgs(string query, DateTimeOffset createdUtc)
        => new() { ["query"] = EffectiveQuery(query, createdUtc), ["maxResults"] = MailWatchLimits.SearchPageSize };

    private static MailWatchPollOutcome Succeeded(MailWatch watch, Found found, DateTimeOffset now)
    {
        var seen = watch.SeenMessageIds.Concat(found.Consumed).ToList();
        if (seen.Count > MailWatchLimits.SeenIdsCap)
        {
            seen = seen[^MailWatchLimits.SeenIdsCap..];
        }

        var next = watch with
        {
            SeenMessageIds = seen,
            ConsecutiveFailures = 0,
            FailureNotified = false,
            NextCheckUtc = now.AddMinutes(watch.CheckEveryMinutes),
        };
        return new MailWatchPollOutcome(next, found.News, found.MayBeMore, null, NotifyFailure: false, Cut: false);
    }

    private static MailWatchPollOutcome Failed(MailWatch watch, string failure, DateTimeOffset now)
    {
        var failures = watch.ConsecutiveFailures + 1;
        var notify = failures >= MailWatchLimits.FailureNotifyAfter && !watch.FailureNotified;
        var next = watch with
        {
            ConsecutiveFailures = failures,
            FailureNotified = watch.FailureNotified || notify,
            NextCheckUtc = now.AddMinutes(watch.CheckEveryMinutes),
        };
        return new MailWatchPollOutcome(next, [], false, failure, notify, Cut: false);
    }
}
