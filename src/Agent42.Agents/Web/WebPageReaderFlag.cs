namespace Agent42.Agents;

/// <summary>
/// The per-request flag that asks the Backend to hide the <c>read_web_page</c> function when the user has no page reader
/// (ADR 0160, the <see cref="HostedWebSearchFlag"/> shape). It travels in <c>ChatOptions.AdditionalProperties</c> because the
/// chat client is shared across conversations and the agent (hence its tool list) is built synchronously at activation, while
/// the user's keys change per call. The grain sets it on every model and records the decision per run in
/// <see cref="TurnContext.WebPageReaderAvailable"/>; the Backend's <c>WebPageReaderGateChatClient</c> strips it on every call
/// and removes the tool when the run has no reader. Without the flag (the fleet, any other caller) the tools are untouched.
/// </summary>
public static class WebPageReaderFlag
{
    /// <summary>The <c>ChatOptions.AdditionalProperties</c> key.</summary>
    public const string PropertyName = "agent42.web_page_reader";
}
