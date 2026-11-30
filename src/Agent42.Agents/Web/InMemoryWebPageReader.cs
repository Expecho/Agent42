namespace Agent42.Agents;

/// <summary>
/// In-memory <see cref="IWebPageReader"/> for local dev (DevHost) and tests: canned text that echoes the URL, capped at
/// <see cref="WebToolLimits.MaxPageTextLength"/> like the real readers.
/// </summary>
public sealed class InMemoryWebPageReader : IWebPageReader
{
    public Task<WebPage> ReadAsync(string url, CancellationToken cancellationToken = default)
    {
        var text = $"A canned offline page body for {url}.";
        var truncated = text.Length > WebToolLimits.MaxPageTextLength;
        return Task.FromResult(new WebPage(
            url, $"Page {url}", truncated ? text[..WebToolLimits.MaxPageTextLength] : text, truncated));
    }
}
