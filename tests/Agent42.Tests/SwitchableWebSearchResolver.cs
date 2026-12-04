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

    public void Reset()
    {
        _pageReader = null;
        _throwOnPageReader = false;
    }

    public Task<IWebSearch> ResolveAsync(string userId, CancellationToken cancellationToken = default) => Task.FromResult(webSearch);

    public Task<bool> HostedClaudeAllowedAsync(string userId, CancellationToken cancellationToken = default) => Task.FromResult(true);

    public Task<IWebPageReader?> ResolvePageReaderAsync(string userId, CancellationToken cancellationToken = default)
        => _throwOnPageReader
            ? throw new InvalidOperationException("page reader settings unavailable")
            : Task.FromResult(_pageReader);
}
