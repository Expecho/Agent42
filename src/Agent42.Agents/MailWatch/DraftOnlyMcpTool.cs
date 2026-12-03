using Microsoft.Extensions.AI;

namespace Agent42.Agents;

/// <summary>
/// The allowlist of a mail-watch turn (ADR 0162, D2), as an <see cref="AIFunction"/> wrapper. Every tool of the
/// conversation's agent is wrapped, outermost (outside the reauth / URL-seeding / elicitation layers), with
/// <see cref="Allowed"/> decided at composition: the watched Gmail-shaped server's reading tools and
/// <c>draft_email</c>, and <c>get_date</c>. In a <see cref="TurnContext.DraftOnly"/> run any other tool returns a fixed
/// notice WITHOUT calling the inner function; in every other run it delegates unchanged.
///
/// <para>It is an allowlist, not a refusal of <c>send_*</c> names: a name list is bypassed by anything the list forgot
/// (a scheduled prompt whose later turn is not draft-only, a fleet task, a push, a fetch). The decision is read from
/// the run's <see cref="TurnContext"/> at invoke time, never from a field (ADR 0106).</para>
/// </summary>
public sealed class DraftOnlyTool(AIFunction inner, bool allowed) : DelegatingAIFunction(inner)
{
    /// <summary>Whether a mail-watch turn may run this tool.</summary>
    public bool Allowed { get; } = allowed;

    protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        => !Allowed && TurnContext.CurrentOrClosed.DraftOnly
            ? ValueTask.FromResult<object?>(MailWatchLimits.DraftOnlyNotice)
            : base.InvokeCoreAsync(arguments, cancellationToken);
}

/// <summary>
/// The second line of the D2 allowlist, for what a function wrapper cannot reach: hosted / provider-side tools
/// (<see cref="HostedWebSearchTool"/>, the code interpreter), tools a context provider adds (skills) and Claude's hosted
/// web search flag. In a <see cref="TurnContext.DraftOnly"/> run it removes from the request every tool that is not an
/// allowed <see cref="DraftOnlyTool"/> and the hosted-search flag, so the model is never offered them. Placed directly
/// around the factory's client: above the Backend's Anthropic hosted-search client, so the flag is gone before that
/// client reads it, and below the function-invoking client, so it runs on every model call of the loop. A normal run
/// passes the request through untouched (the same instance).
/// </summary>
public sealed class DraftOnlyChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var turn = TurnContext.CurrentOrClosed;
        var response = await base.GetResponseAsync(messages, Restrict(options, turn), cancellationToken);
        if (turn.DraftOnly)
        {
            foreach (var message in response.Messages)
            {
                DropUnofferedCalls(message.Contents, options);
            }
        }

        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var turn = TurnContext.CurrentOrClosed;
        await foreach (var update in base.GetStreamingResponseAsync(messages, Restrict(options, turn), cancellationToken))
        {
            if (turn.DraftOnly)
            {
                DropUnofferedCalls(update.Contents, options);
            }

            yield return update;
        }
    }

    /// <summary>
    /// Removes from a model reply every function call whose tool was not offered this run. The function-invoking client
    /// above holds the FULL tool list (a context provider's tools such as load_skill are in it, unwrapped), so a model
    /// steered by mail text could still name one; the call never reaches that client.
    /// </summary>
    public static void DropUnofferedCalls(IList<AIContent> contents, ChatOptions? options)
    {
        var offered = (options?.Tools ?? []).Where(t => t is DraftOnlyTool { Allowed: true }).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        for (var i = contents.Count - 1; i >= 0; i--)
        {
            if (contents[i] is FunctionCallContent call && !offered.Contains(call.Name))
            {
                contents.RemoveAt(i);
            }
        }
    }

    /// <summary>The options a run may send: <paramref name="options"/> itself unless the run is draft-only.</summary>
    public static ChatOptions? Restrict(ChatOptions? options, TurnContext turn)
    {
        if (options is null || !turn.DraftOnly)
        {
            return options;
        }

        var restricted = options.Clone();
        restricted.Tools = [.. (options.Tools ?? []).Where(t => t is DraftOnlyTool { Allowed: true })];
        restricted.AdditionalProperties?.Remove(HostedWebSearchFlag.PropertyName);
        return restricted;
    }
}
