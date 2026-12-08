namespace Agent42.Agents;

/// <summary>
/// Resolves the web search a given user should run (ADR 0157): their own order, keys and enable toggles over the operator
/// fallback. A seam beside <see cref="IWebSearch"/> rather than a change to it, because <c>SearchAsync</c> has no user and
/// every fake, test silo and DevHost registers it. Callers resolve <b>per call</b> (the resolver caches by user and version),
/// never at activation, so a saved change applies to the next search of a live conversation.
/// </summary>
public interface IUserWebSearchResolver
{
    /// <summary>The user's web search for this call. Never null; with nothing saved it is the operator's.</summary>
    Task<IWebSearch> ResolveAsync(string userId, CancellationToken cancellationToken = default);

    /// <summary>Whether the user allows Claude's hosted web search (ADR 0156/0157). Default true.</summary>
    Task<bool> HostedClaudeAllowedAsync(string userId, CancellationToken cancellationToken = default);

    /// <summary>Whether the user switched off the exact-URL fetch allowlist (ADR 0164). Default false (strict).</summary>
    Task<bool> AnyPublicUrlAllowedAsync(string userId, CancellationToken cancellationToken = default);

    /// <summary>The user's page reader (ADR 0160), or null when none is configured. Resolved per call, like the search.</summary>
    Task<IWebPageReader?> ResolvePageReaderAsync(string userId, CancellationToken cancellationToken = default);
}

/// <summary>
/// The default resolver, registered with <c>TryAdd</c> by <c>AddAgent42Silo()</c> (ADR 0105): everyone gets the singleton
/// <see cref="IWebSearch"/>, so DevHost and test silos need no change. The Backend registers the real one first.
/// </summary>
public sealed class SingletonUserWebSearchResolver(IWebSearch webSearch, IWebPageReader? pageReader = null) : IUserWebSearchResolver
{
    public Task<IWebPageReader?> ResolvePageReaderAsync(string userId, CancellationToken cancellationToken = default) =>
        Task.FromResult(pageReader);

    public Task<IWebSearch> ResolveAsync(string userId, CancellationToken cancellationToken = default) =>
        Task.FromResult(webSearch);

    public Task<bool> HostedClaudeAllowedAsync(string userId, CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    // DevHost and test silos stay strict (ADR 0105/0164).
    public Task<bool> AnyPublicUrlAllowedAsync(string userId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
}
