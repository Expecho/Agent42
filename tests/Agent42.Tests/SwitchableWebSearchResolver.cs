using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>
/// The test silo's <see cref="IUserWebSearchResolver"/> (ADR 0160): the singleton search, with a page reader and a failure a
/// test can switch on per silo. Reset between tests by <c>SharedClusterFixture.ResetSiloState</c>. Registered as its concrete
/// type too, so a test can fetch it from the silo container.
/// </summary>
public sealed class SwitchableWebSearchResolver(IWebSearch webSearch) : IUserWebSearchResolver
{
    private volatile IWebPageReader? _pageReader;

    private volatile bool _throwOnPageReader;

    private volatile bool _anyPublicUrlAllowed;

    private volatile bool _throwOnAnyPublicUrl;

    public IWebPageReader? PageReader
    {
        get => _pageReader;
        set => _pageReader = value;
    }

    public bool ThrowOnPageReader
    {
        get => _throwOnPageReader;
        set => _throwOnPageReader = value;
    }

    public bool AnyPublicUrlAllowed
    {
        get => _anyPublicUrlAllowed;
        set => _anyPublicUrlAllowed = value;
    }

    public bool ThrowOnAnyPublicUrl
    {
        get => _throwOnAnyPublicUrl;
        set => _throwOnAnyPublicUrl = value;
    }

    public void Reset()
    {
        _anyPublicUrlAllowed = false;
        _throwOnAnyPublicUrl = false;
        _pageReader = null;
        _throwOnPageReader = false;
    }

    public Task<IWebSearch> ResolveAsync(string userId, CancellationToken cancellationToken = default) => Task.FromResult(webSearch);

    public Task<bool> HostedClaudeAllowedAsync(string userId, CancellationToken cancellationToken = default) => Task.FromResult(true);

    public Task<bool> AnyPublicUrlAllowedAsync(string userId, CancellationToken cancellationToken = default)
        => _throwOnAnyPublicUrl
            ? throw new InvalidOperationException("web search settings unavailable")
            : Task.FromResult(_anyPublicUrlAllowed);

    public Task<IWebPageReader?> ResolvePageReaderAsync(string userId, CancellationToken cancellationToken = default)
        => _throwOnPageReader
            ? throw new InvalidOperationException("page reader settings unavailable")
            : Task.FromResult(_pageReader);
}
