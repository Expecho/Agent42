using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// Builds the web-search chain (ADR 0155): Tavily and Firecrawl when their operator keys are set, then the SearXNG
/// sidecar. The <see cref="HindsightRegistration"/> shape: a key-gated named client per provider, in its own file because
/// <c>Program.cs</c> is at the complexity ceiling (ADR 0050).
///
/// <para>Keys are optional. An unset value reaches the app as an <b>empty string</b> through Bicep and env vars, so
/// <see cref="string.IsNullOrWhiteSpace(string?)"/> decides, and with no key at all <c>IWebSearch</c> is the bare
/// <see cref="SearxngWebSearch"/>: no keys behaves exactly as before.</para>
/// </summary>
public static class WebSearchChainRegistration
{
    /// <summary>The chain order when <c>WebSearch:Providers</c> is blank.</summary>
    public const string DefaultOrder = "tavily,firecrawl,exa,searxng";

    // A client allows slightly longer than the chain's per-attempt cap, so the chain's own timer decides.
    private static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(6);

    // Page reading (ADR 0160): a vendor scrape can render JS, so it is given far longer than a search.
    private static readonly TimeSpan PageClientTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The effective order from <c>WebSearch:Providers</c> (comma-separated, so it works as an env var). Blank means the
    /// default. An unknown name is dropped and returned in <paramref name="unknown"/> (a typo must not take the app
    /// down). <c>searxng</c> is appended last when the list omits it, and kept last when it appears mid-list.
    /// </summary>
    public static IReadOnlyList<string> ParseOrder(string? raw, out IReadOnlyList<string> unknown)
    {
        var known = new[] { TavilyWebSearch.Provider, FirecrawlWebSearch.Provider, ExaWebSearch.Provider };
        var order = new List<string>();
        var bad = new List<string>();
        var names = (string.IsNullOrWhiteSpace(raw) ? DefaultOrder : raw)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var name in names.Select(n => n.ToLowerInvariant()))
        {
            if (name == SearxngSearchProvider.Provider)
            {
                continue; // always appended last below
            }

            if (!known.Contains(name))
            {
                bad.Add(name);
            }
            else if (!order.Contains(name))
            {
                order.Add(name);
            }
        }

        order.Add(SearxngSearchProvider.Provider);
        unknown = bad;
        return order;
    }

    public static void AddWebSearchChain(this IServiceCollection services, IConfiguration configuration)
    {
        var operatorConfig = WebSearchOperatorConfig.Read(configuration);

        services.AddSingleton(operatorConfig);
        services.AddSingleton<WebSearchCooldowns>();
        AddKeyedClients(services);

        services.AddSingleton(sp => new SearxngWebSearch(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(SearxngWebSearch.HttpClientName),
            sp.GetRequiredService<ILogger<SearxngWebSearch>>()));

        services.AddSingleton<IWebSearch>(sp =>
        {
            var searxng = sp.GetRequiredService<SearxngWebSearch>();
            var logger = sp.GetRequiredService<ILogger<FallbackWebSearch>>();
            foreach (var name in operatorConfig.Unknown)
            {
                logger.LogWarning("WebSearch:Providers names an unknown provider {Provider}; it is ignored.", name);
            }

            if (operatorConfig.Keys.Count == 0)
            {
                return searxng;
            }

            var providers = CreateProviders(
                operatorConfig.Order, name => (operatorConfig.Keys.GetValueOrDefault(name), false), searxng,
                sp.GetRequiredService<IHttpClientFactory>());
            logger.LogInformation("Web search chain: {Order}.", string.Join(" > ", providers.Select(p => p.Name)));
            return new FallbackWebSearch(providers, sp.GetRequiredService<WebSearchCooldowns>(), logger);
        });

        // The operator's page reader (ADR 0160): registered only with an operator key, so no key means no reader (null).
        if (operatorConfig.Keys.Count > 0)
        {
            services.AddSingleton<IWebPageReader>(sp =>
            {
                var readers = CreatePageReaders(
                    operatorConfig.Order, name => (operatorConfig.Keys.GetValueOrDefault(name), false),
                    sp.GetRequiredService<IHttpClientFactory>());
                return new FallbackWebPageReader(
                    readers, sp.GetRequiredService<WebSearchCooldowns>(), sp.GetRequiredService<ILogger<FallbackWebPageReader>>());
            });
        }

        // The per-user resolver (ADR 0157). Registered before AddAgent42Silo(), whose default would hand out the singleton.
        services.AddSingleton<IUserWebSearchResolver, UserWebSearchResolver>();
    }

    /// <summary>
    /// The providers of one chain, in <paramref name="order"/>, each with the key <paramref name="keyFor"/> returns. A keyed
    /// provider without a key is skipped (zero calls). SearXNG needs none. A key the user saved (<c>PerUser</c>) benches by its
    /// own identity; an operator key by the provider name.
    /// </summary>
    internal static List<IWebSearchProvider> CreateProviders(
        IEnumerable<string> order, Func<string, (string? Key, bool PerUser)> keyFor, IWebSearch searxng, IHttpClientFactory factory)
    {
        var providers = new List<IWebSearchProvider>();
        foreach (var name in order)
        {
            if (name == SearxngSearchProvider.Provider)
            {
                providers.Add(new SearxngSearchProvider(searxng));
            }
            else if (keyFor(name) is { Key: { } key, PerUser: var perUser })
            {
                providers.Add(Create(name, key, perUser, factory));
            }
        }

        return providers;
    }

    /// <summary>
    /// The page readers of one chain (ADR 0160), in <paramref name="order"/>: only keyed providers that have a key (SearXNG has no
    /// page reader). Same key and bench identity rules as <see cref="CreateProviders"/>.
    /// </summary>
    internal static List<KeyedWebPageReader> CreatePageReaders(
        IEnumerable<string> order, Func<string, (string? Key, bool PerUser)> keyFor, IHttpClientFactory factory)
    {
        var readers = new List<KeyedWebPageReader>();
        foreach (var name in order)
        {
            if (name != SearxngSearchProvider.Provider && keyFor(name) is { Key: { } key, PerUser: var perUser })
            {
                readers.Add(CreateReader(name, key, perUser, factory));
            }
        }

        return readers;
    }

    private static KeyedWebPageReader CreateReader(string name, string key, bool perUser, IHttpClientFactory factory) => name switch
    {
        TavilyWebSearch.Provider => new TavilyWebPageReader(factory.CreateClient(TavilyWebPageReader.HttpClientName), key, perUser),
        ExaWebSearch.Provider => new ExaWebPageReader(factory.CreateClient(ExaWebPageReader.HttpClientName), key, perUser),
        _ => new FirecrawlWebPageReader(factory.CreateClient(FirecrawlWebPageReader.HttpClientName), key, perUser),
    };

    private static IWebSearchProvider Create(string name, string key, bool perUser, IHttpClientFactory factory) => name switch
    {
        TavilyWebSearch.Provider => new TavilyWebSearch(factory.CreateClient(TavilyWebSearch.HttpClientName), key, perUser),
        ExaWebSearch.Provider => new ExaWebSearch(factory.CreateClient(ExaWebSearch.HttpClientName), key, perUser),
        _ => new FirecrawlWebSearch(factory.CreateClient(FirecrawlWebSearch.HttpClientName), key, perUser),
    };

    // Both vendor clients are registered unconditionally now (a user can bring a key the operator never set), each with the
    // resilience pipeline AddServiceDefaults applies to every other client removed: retries would multiply the stall on the
    // non-reentrant grain, and the chain is the retry (CLAUDE.md rule 8). With no key a provider is never built, so no call
    // is made. See WebRegistration for EXTEXP0001.
    private static void AddKeyedClients(IServiceCollection services)
    {
#pragma warning disable EXTEXP0001
        foreach (var (clientName, baseAddress) in new[]
        {
            (TavilyWebSearch.HttpClientName, "https://api.tavily.com/"),
            (FirecrawlWebSearch.HttpClientName, "https://api.firecrawl.dev/"),
            (ExaWebSearch.HttpClientName, "https://api.exa.ai/"),
        })
        {
            services.AddHttpClient(clientName, http =>
            {
                http.BaseAddress = new Uri(baseAddress);
                http.Timeout = ClientTimeout;
            })
                .RemoveAllResilienceHandlers();
        }

        // Page reading (ADR 0160) gets its own clients: a scrape is slower than a search, so a longer timeout, and the same
        // base addresses with the resilience pipeline removed (the chain is the retry).
        foreach (var (clientName, baseAddress) in new[]
        {
            (TavilyWebPageReader.HttpClientName, "https://api.tavily.com/"),
            (FirecrawlWebPageReader.HttpClientName, "https://api.firecrawl.dev/"),
            (ExaWebPageReader.HttpClientName, "https://api.exa.ai/"),
        })
        {
            services.AddHttpClient(clientName, http =>
            {
                http.BaseAddress = new Uri(baseAddress);
                http.Timeout = PageClientTimeout;
            })
                .RemoveAllResilienceHandlers();
        }
#pragma warning restore EXTEXP0001
    }
}

/// <summary>
/// The operator's web-search configuration (ADR 0155): the order from <c>WebSearch:Providers</c> and the non-blank operator keys
/// by provider name. It is the fallback under a user's own settings (ADR 0157): a user who saved nothing, or has no key for a
/// provider, gets this.
/// </summary>
public sealed record WebSearchOperatorConfig(
    IReadOnlyList<string> Order, IReadOnlyList<string> Unknown, IReadOnlyDictionary<string, string> Keys)
{
    /// <summary>Reads <c>WebSearch:Providers</c> and the keys of the providers named in it.</summary>
    public static WebSearchOperatorConfig Read(IConfiguration configuration)
    {
        var order = WebSearchChainRegistration.ParseOrder(configuration["WebSearch:Providers"], out var unknown);
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in order.Where(n => n != SearxngSearchProvider.Provider))
        {
            var key = configuration[$"WebSearch:{char.ToUpperInvariant(name[0])}{name[1..]}:ApiKey"];
            if (!string.IsNullOrWhiteSpace(key))
            {
                keys[name] = key.Trim();
            }
        }

        return new WebSearchOperatorConfig(order, unknown, keys);
    }
}
