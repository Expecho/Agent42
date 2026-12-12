using Microsoft.Extensions.AI;

namespace Agent42.Agents;

/// <summary>
/// The tool-call cap of a single-agent background run (ADR 0165). The function-invoking client's
/// <c>MaximumIterationsPerRequest</c> belongs to the client instance (default 40), not to a call, so it cannot be set for one
/// kind of run. This client sits BELOW it, sees every model call of the loop, and counts them on the run's
/// <see cref="TurnContext"/> (rule 6, never a grain field). Past <see cref="TurnContext.MaxToolIterations"/> it removes the
/// tools and asks the model to answer with what it has, so the loop ends on its own, then appends a visible notice. An
/// ordinary run (and a closed context) passes through untouched, the same instances.
/// </summary>
public sealed class BackgroundRunChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    /// <summary>The notice appended to the reply of a run the cap ended.</summary>
    public const string CapNotice = "\n\n(This background run stopped at its tool-call limit; the answer above uses what it had gathered by then.)";

    private const string WrapUp =
        "You have reached the tool-call limit for this background run. Do not call any more tools. "
        + "Answer now with what you have, and say what is missing or unfinished.";

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var turn = TurnContext.CurrentOrClosed;
        if (!ExceedsCap(turn))
        {
            return await base.GetResponseAsync(messages, options, cancellationToken);
        }

        var response = await base.GetResponseAsync([.. messages, new ChatMessage(ChatRole.User, WrapUp)], WithoutTools(options), cancellationToken);
        response.Messages.LastOrDefault(m => m.Role == ChatRole.Assistant)?.Contents.Add(new TextContent(CapNotice));
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var turn = TurnContext.CurrentOrClosed;
        if (!ExceedsCap(turn))
        {
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                yield return update;
            }

            yield break;
        }

        await foreach (var update in base.GetStreamingResponseAsync([.. messages, new ChatMessage(ChatRole.User, WrapUp)], WithoutTools(options), cancellationToken))
        {
            yield return update;
        }

        yield return new ChatResponseUpdate(ChatRole.Assistant, CapNotice);
    }

    // Counts this model call and reports whether it is past the cap. Only a background run counts at all.
    private static bool ExceedsCap(TurnContext turn)
    {
        if (turn.MaxToolIterations is not { } cap)
        {
            return false;
        }

        if (turn.RecordModelCall() <= cap)
        {
            return false;
        }

        turn.RecordIterationCapHit();
        return true;
    }

    private static ChatOptions WithoutTools(ChatOptions? options)
    {
        var clone = options?.Clone() ?? new ChatOptions();
        clone.Tools = [];
        clone.ToolMode = ChatToolMode.None;
        return clone;
    }
}
