namespace Agent42.Agents;

/// <summary>
/// The per-request flag that asks the Backend to swap the <c>web_search</c> function for a provider's own web search
/// (ADR 0156). It travels in <c>ChatOptions.AdditionalProperties</c> (the <see cref="PromptCacheKey"/> shape) because the
/// chat client is shared across conversations. The grain sets it for a model with
/// <see cref="ModelCapabilities.SupportsHostedWebSearch"/>; the Backend's <c>AnthropicHostedWebSearchChatClient</c> strips it
/// on every call and decides whether to swap. Without the flag (the fleet, any other caller) the tools are untouched.
/// </summary>
public static class HostedWebSearchFlag
{
    /// <summary>The <c>ChatOptions.AdditionalProperties</c> key.</summary>
    public const string PropertyName = "agent42.hosted_web_search";
}
