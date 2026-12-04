namespace Agent42.Agents;

/// <summary>
/// One page read through a search vendor (ADR 0160). Persisted into the session as a tool result, so <see cref="Text"/> is
/// capped at <see cref="WebToolLimits.MaxPageTextLength"/>; <see cref="Truncated"/> says the cap cut it.
/// </summary>
public sealed record WebPage(string Url, string Title, string Text, bool Truncated);

/// <summary>Why a page read failed, so callers know whether to bench the provider or only report the URL.</summary>
public enum WebPageReadFailure
{
    /// <summary>This URL could not be read (blocked, empty, not found). Per-URL: the provider is not benched.</summary>
    Unreadable,

    /// <summary>The provider failed (key rejected, credits exhausted, rate limited, down). Try the next one.</summary>
    ProviderFailed,
}

/// <summary>The curated failure of <see cref="IWebPageReader.ReadAsync"/>; the message is safe to show the model.</summary>
public sealed class WebPageReadException(WebPageReadFailure kind, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public WebPageReadFailure Kind { get; } = kind;
}

/// <summary>Reads one web page as text (ADR 0160). Implementations throw <see cref="WebPageReadException"/> on failure.</summary>
public interface IWebPageReader
{
    Task<WebPage> ReadAsync(string url, CancellationToken cancellationToken = default);
}
