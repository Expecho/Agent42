using System.Diagnostics;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// <see cref="IWebPageReader"/> over an ordered list of keyed vendor readers (ADR 0160): the first success wins. It shares
/// <see cref="WebSearchCooldowns"/> with <see cref="FallbackWebSearch"/>, keyed by the same <c>BenchKey</c>, so a key the search
/// chain benched is skipped here and the other way round. A provider failure (<see cref="WebSearchProviderException"/>) benches
/// the key and moves on; an unreadable page (<see cref="WebPageReadException"/> <c>Unreadable</c>) moves on without benching.
/// The final message is curated (provider names and kinds only): it reaches the model, so never a body or the URL.
/// </summary>
public sealed class FallbackWebPageReader(
    IReadOnlyList<KeyedWebPageReader> readers,
    WebSearchCooldowns cooldowns,
    ILogger logger) : IWebPageReader
{
    /// <summary>Activity tag: the provider that read the page.</summary>
    public const string ProviderTag = "webpage.provider";

    /// <summary>Activity tag: comma-separated <c>name:reason</c> of providers skipped or failed.</summary>
    public const string SkippedTag = "webpage.skipped";

    public async Task<WebPage> ReadAsync(string url, CancellationToken cancellationToken = default)
    {
        var skipped = new List<string>();
        var unreadable = false;

        foreach (var reader in readers)
        {
            if (cooldowns.TryGetBenched(reader.BenchKey, out var benched))
            {
                skipped.Add($"{reader.Name}:benched-{FallbackWebSearch.Describe(benched.Kind)}");
                continue;
            }

            var (page, wasUnreadable) = await TryAsync(reader, url, cancellationToken, skipped);
            unreadable |= wasUnreadable;
            if (page is not null)
            {
                Record(reader.Name, skipped);
                return page;
            }
        }

        Record(null, skipped);
        throw new WebPageReadException(
            unreadable ? WebPageReadFailure.Unreadable : WebPageReadFailure.ProviderFailed,
            $"The page could not be read: no provider could read it ({string.Join(", ", skipped)}).");
    }

    private async Task<(WebPage? Page, bool Unreadable)> TryAsync(
        KeyedWebPageReader reader, string url, CancellationToken caller, List<string> skipped)
    {
        try
        {
            return (await reader.ReadAsync(url, caller), false);
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
            throw; // The caller left. Not a provider failure, so nothing is benched.
        }
        catch (WebPageReadException ex) when (ex.Kind == WebPageReadFailure.Unreadable)
        {
            skipped.Add($"{reader.Name}:unreadable");
            return (null, true);
        }
        catch (WebSearchProviderException ex)
        {
            Fail(reader, ex.Kind, ex.RetryAfter, skipped);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Timeout, network, parse: a provider we cannot classify is transient. The message is dropped on purpose.
            Fail(reader, WebSearchFailureKind.Transient, null, skipped);
        }

        return (null, false);
    }

    private void Fail(KeyedWebPageReader reader, WebSearchFailureKind kind, TimeSpan? retryAfter, List<string> skipped)
    {
        skipped.Add($"{reader.Name}:{FallbackWebSearch.Describe(kind)}");
        cooldowns.Bench(reader.BenchKey, kind, retryAfter);
        if (kind == WebSearchFailureKind.Unauthorized)
        {
            logger.LogError("Page reader {Provider} rejected its API key; benched. Check the key.", reader.Name);
        }
        else
        {
            logger.LogWarning("Page reader {Provider} failed ({Kind}); benched.", reader.Name, kind);
        }
    }

    // Kinds and names only: no URL, no keys (ADR 0160).
    private void Record(string? answered, List<string> skipped)
    {
        var activity = Activity.Current;
        if (answered is not null)
        {
            logger.LogDebug("Page read by {Provider}; skipped: {Skipped}.", answered, string.Join(",", skipped));
            activity?.SetTag(ProviderTag, answered);
        }

        if (skipped.Count > 0)
        {
            activity?.SetTag(SkippedTag, string.Join(",", skipped));
        }
    }
}
