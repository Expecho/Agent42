using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Agent42.Agents;
using Anthropic.Exceptions;
using Microsoft.Extensions.AI;

namespace Agent42.Backend;

/// <summary>
/// Process-wide record of which Anthropic <b>provider identities</b> have had hosted web search rejected (ADR 0156).
///
/// <para>The key is <c>kind|endpoint|</c> plus a short hash of the API key, never the key and never logged. A rejection is
/// a property of one Anthropic organization and its Console setting, i.e. of one user's key, while every user shares the
/// same endpoint and model names, so a key of <c>kind|endpoint|model</c> (the <see cref="ReasoningSummaryFallbackChatClient"/>
/// shape, right for a model property) would let one user with web search switched off turn it off for everyone.</para>
/// </summary>
public static class HostedWebSearchAvailability
{
    /// <summary>
    /// How long a rejection is remembered. A Console toggle is rare and a retry costs one rejected call, so an hour
    /// notices a re-enable without hammering the API.
    /// </summary>
    public static readonly TimeSpan Cooldown = TimeSpan.FromHours(1);

    private static readonly ConcurrentDictionary<string, DateTimeOffset> Benched = new();

    /// <summary>The identity of one provider: kind, endpoint and a short hash of the key. Never the key itself.</summary>
    public static string IdentityOf(ProviderKind kind, string? endpoint, string? apiKey) =>
        $"{kind}|{endpoint}|{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey ?? "")))[..12]}";

    public static bool IsBenched(string identity, TimeProvider time) =>
        Benched.TryGetValue(identity, out var until) && until > time.GetUtcNow();

    /// <summary>Benches the identity; true when it was not already benched (so the caller logs once).</summary>
    public static bool Bench(string identity, TimeProvider time)
    {
        var wasBenched = IsBenched(identity, time);
        Benched[identity] = time.GetUtcNow() + Cooldown;
        return !wasBenched;
    }

    /// <summary>Forgets every rejection. For tests, which share the process.</summary>
    public static void ForgetAll() => Benched.Clear();
}

/// <summary>
/// Swaps the <c>web_search</c> function for Anthropic's own <see cref="HostedWebSearchTool"/> at the provider boundary, with
/// an automatic fallback (ADR 0156). Sits below the agent's function-invoking layer, so the grain keeps registering the
/// SearXNG shim and its URL bookkeeping; this client replaces that one tool per request only when all of these hold:
/// <list type="bullet">
/// <item>the request carries <see cref="HostedWebSearchFlag"/> (set by the chat grain for a capable model), so the fleet and
/// any other caller of the Claude client are untouched (ADR 0097 d4);</item>
/// <item>the user allows it this run (<see cref="TurnContext.HostedWebSearchAllowed"/>, ADR 0157; the closed context says no);</item>
/// <item>the turn is interactive (<see cref="TurnContext.Interactive"/>): hosted search is billed per search on the user's
/// own key with no <c>max_uses</c>, so stored agents, the research agent, reminders and inbound email keep the shim;</item>
/// <item>hosted search is not benched for this provider identity (<see cref="HostedWebSearchAvailability"/>) and the
/// <c>WebSearch:AnthropicHosted</c> kill switch is on.</item>
/// </list>
/// The flag is stripped on every call. When Anthropic rejects the tool (an HTTP 400 or 403 whose message names web search:
/// the Console setting is off, or the model lacks the tool) the identity is benched, the rejection is logged once, and the
/// request is retried once <b>without</b> the swap so the shim answers. An unclassified error, a cancellation or a second
/// rejection is never retried.
///
/// <para>In-band <c>web_search_tool_result_error</c> results (HTTP 200) are not rejections: no retry, no bench (ADR 0156).</para>
/// </summary>
public sealed class AnthropicHostedWebSearchChatClient(
    IChatClient inner, string identity, ILogger logger, bool enabled = true, TimeProvider? time = null)
    : DelegatingChatClient(inner)
{
    private const string ShimName = "web_search";

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        var (plain, swapped) = Rewrite(options);
        if (swapped is null)
        {
            return await base.GetResponseAsync(list, plain, cancellationToken);
        }

        try
        {
            return await base.GetResponseAsync(list, swapped, cancellationToken);
        }
        catch (Exception ex) when (IsRejection(ex))
        {
            OnRejected();
        }

        return await base.GetResponseAsync(list, plain, cancellationToken);
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        var (plain, swapped) = Rewrite(options);
        if (swapped is null)
        {
            await foreach (var update in base.GetStreamingResponseAsync(list, plain, cancellationToken))
            {
                yield return update;
            }

            yield break;
        }

        // The rejection is an HTTP error raised on the first read, before any update exists, so the retry can still be
        // transparent. C# forbids `yield` inside a `try` that has a `catch`, hence the manual enumerator.
        await using var enumerator = base.GetStreamingResponseAsync(list, swapped, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);
        var first = await TryReadFirstAsync(enumerator);

        if (first is null)
        {
            await foreach (var update in base.GetStreamingResponseAsync(list, plain, cancellationToken))
            {
                yield return update;
            }

            yield break;
        }

        var hasNext = first.Value;
        while (hasNext)
        {
            yield return enumerator.Current;
            hasNext = await enumerator.MoveNextAsync();
        }
    }

    /// <summary>The first read of the swapped stream: null when the hosted tool was rejected (already reported), else whether an update exists.</summary>
    private async Task<bool?> TryReadFirstAsync(IAsyncEnumerator<ChatResponseUpdate> enumerator)
    {
        try
        {
            return await enumerator.MoveNextAsync();
        }
        catch (Exception ex) when (IsRejection(ex))
        {
            OnRejected();
            return null;
        }
    }

    /// <summary>
    /// A rejection of the hosted tool: an Anthropic 400 or 403 whose message names web search AND says it is unavailable
    /// ("not enabled", "not supported", ...). The exact text is not documented (ADR 0156), so a status alone never counts, and
    /// neither does a mention of the tool alone: a 400 about malformed server-tool history also names it, and benching every
    /// conversation for an hour over that would be wrong. Anything else propagates.
    /// </summary>
    public static bool IsRejection(Exception ex) =>
        ex is AnthropicApiException { StatusCode: System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Forbidden } api
        && (IsToolUnavailable(api.ApiMessage) || IsToolUnavailable(api.ResponseBody));

    private static readonly string[] Unavailable =
        ["not enabled", "not supported", "unsupported", "disabled", "not available", "not allowed"];

    private static bool IsToolUnavailable(string? text) =>
        text is not null
        && (text.Contains("web search", StringComparison.OrdinalIgnoreCase)
            || text.Contains("web_search", StringComparison.OrdinalIgnoreCase))
        && Unavailable.Any(phrase => text.Contains(phrase, StringComparison.OrdinalIgnoreCase));

    private void OnRejected()
    {
        if (HostedWebSearchAvailability.Bench(identity, _time))
        {
            // A fixed message: no key, no hash, no response body.
            logger.LogWarning(
                "Anthropic rejected hosted web search for this provider (is web search enabled in the Claude Console, "
                + "and does the model support it?). Falling back to the web_search function for {Cooldown}.",
                HostedWebSearchAvailability.Cooldown);
        }
    }

    // Always returns options with the flag stripped (a clone, never a mutation: the grain's ChatOptions is shared), and a
    // second, swapped clone only when every condition for the swap holds.
    private (ChatOptions? Plain, ChatOptions? Swapped) Rewrite(ChatOptions? options)
    {
        if (options?.AdditionalProperties?.ContainsKey(HostedWebSearchFlag.PropertyName) is not true)
        {
            return (options, null);
        }

        var plain = options.Clone();
        var rest = new AdditionalPropertiesDictionary(options.AdditionalProperties);
        rest.Remove(HostedWebSearchFlag.PropertyName);
        plain.AdditionalProperties = rest.Count > 0 ? rest : null;

        if (!enabled
            || TurnContext.CurrentOrClosed is not { Interactive: true, HostedWebSearchAllowed: true }
            || HostedWebSearchAvailability.IsBenched(identity, _time)
            || plain.Tools?.Any(IsShim) is not true)
        {
            return (plain, null);
        }

        var swapped = plain.Clone();
        swapped.Tools = [.. plain.Tools.Select(t => IsShim(t) ? new HostedWebSearchTool() : t)];
        return (plain, swapped);
    }

    private static bool IsShim(AITool tool) => tool is AIFunctionDeclaration && tool.Name == ShimName;
}
