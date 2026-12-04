using System.Runtime.CompilerServices;
using Agent42.Agents;
using Microsoft.Extensions.AI;

namespace Agent42.Backend;

/// <summary>
/// Hides the <c>read_web_page</c> function from the model for a run whose user has no page reader (ADR 0160, the
/// <see cref="HostedWebSearchFlag"/> / <c>AnthropicHostedWebSearchChatClient</c> shape). The grain registers the tool at build
/// time on every branch and records <see cref="TurnContext.WebPageReaderAvailable"/> when each run starts; this client sits below
/// the agent's function-invoking layer, where the tools are already in <see cref="ChatOptions"/>, and drops the one tool per
/// request. Only a request that carries <see cref="WebPageReaderFlag"/> is touched, so the fleet (which decides at build time)
/// and any other caller keep their tools. The flag is stripped on every call. Options are cloned, never mutated: the grain's
/// <see cref="ChatOptions"/> is shared by every run. The closed context says no (fail closed).
/// </summary>
public sealed class WebPageReaderGateChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    private const string ToolName = "read_web_page";

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => base.GetResponseAsync(messages, Rewrite(options), cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
        => base.GetStreamingResponseAsync(messages, Rewrite(options), cancellationToken);

    internal static ChatOptions? Rewrite(ChatOptions? options)
    {
        if (options?.AdditionalProperties?.ContainsKey(WebPageReaderFlag.PropertyName) is not true)
        {
            return options;
        }

        var clone = options.Clone();
        var rest = new AdditionalPropertiesDictionary(options.AdditionalProperties);
        rest.Remove(WebPageReaderFlag.PropertyName);
        clone.AdditionalProperties = rest.Count > 0 ? rest : null;

        if (!TurnContext.CurrentOrClosed.WebPageReaderAvailable && clone.Tools is { Count: > 0 } tools)
        {
            clone.Tools = [.. tools.Where(t => !IsReadWebPage(t))];
        }

        return clone;
    }

    private static bool IsReadWebPage(AITool tool) => tool is AIFunctionDeclaration && tool.Name == ToolName;
}
