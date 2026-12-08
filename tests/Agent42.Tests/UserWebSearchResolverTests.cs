using Agent42.Agents;
using Agent42.Backend;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agent42.Tests;

// ADR 0157: the plan (the pure resolution rule table) and the resolver (grain read, chain build, cache by version).
public sealed class UserWebSearchResolverTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private static readonly IProviderSecretProtector Protector =
        new ProviderSecretProtector(new EphemeralDataProtectionProvider(), NullLogger<ProviderSecretProtector>.Instance);

    private static WebSearchOperatorConfig Operator(params (string, string)[] keys) =>
        new(["tavily", "firecrawl", "searxng"], [], keys.ToDictionary(k => k.Item1, k => k.Item2));

    private static UserWebSearchConfig Config(
        (string Provider, bool Enabled)[]? order = null, string? tavily = null, string? firecrawl = null, bool hosted = true) =>
        new([.. (order ?? []).Select(o => new WebSearchOrderEntry(o.Provider, o.Enabled))], 1,
            tavily is null ? null : Protector.Protect(tavily), firecrawl is null ? null : Protector.Protect(firecrawl), !hosted);

    private static WebSearchPlan Plan(UserWebSearchConfig config, WebSearchOperatorConfig op) =>
        WebSearchPlan.Compute(config, op, Protector.Unprotect);

    [Fact]
    public async Task SingletonResolver_PageReader_IsNullWithoutOne_AndTheReaderWhenGiven()
    {
        var search = new InMemoryWebSearch();
        var reader = new InMemoryWebPageReader();

        Assert.Null(await new SingletonUserWebSearchResolver(search).ResolvePageReaderAsync("u"));
        Assert.Same(reader, await new SingletonUserWebSearchResolver(search, reader).ResolvePageReaderAsync("u"));
    }

    [Fact]
    public async Task InMemoryWebPageReader_CapsTheText()
    {
        var page = await new InMemoryWebPageReader().ReadAsync("https://example.com/" + new string('a', WebToolLimits.MaxPageTextLength));

        Assert.True(page.Truncated);
        Assert.Equal(WebToolLimits.MaxPageTextLength, page.Text.Length);
    }

    // --- the resolution rule table ---------------------------------------------------------------------------------

    [Fact]
    public void NothingSaved_FollowsTheOperatorOrder_AndOperatorKeys()
    {
        var plan = Plan(UserWebSearchConfig.Empty, Operator(("firecrawl", "op-f")));

        Assert.Equal(["firecrawl", "searxng"], plan.ActiveOrder);
        Assert.Equal("op-f", plan.Entries.Single(e => e.Provider == "firecrawl").Key);
        Assert.False(plan.Entries.Single(e => e.Provider == "firecrawl").KeyIsUsers);
    }

    [Fact]
    public void NothingSaved_AndNoOperatorKeys_IsTheBareSearxng()
    {
        Assert.Equal(["searxng"], Plan(UserWebSearchConfig.Empty, Operator()).ActiveOrder);
    }

    [Fact]
    public void AUserKey_BeatsTheOperatorKey_PerProvider_AndTheOperatorKeyFillsTheRest()
    {
        var plan = Plan(Config(tavily: "user-t"), Operator(("tavily", "op-t"), ("firecrawl", "op-f")));

        var tavily = plan.Entries.Single(e => e.Provider == "tavily");
        var firecrawl = plan.Entries.Single(e => e.Provider == "firecrawl");
        Assert.Equal(("user-t", true, true), (tavily.Key, tavily.KeyIsUsers, tavily.HasOperatorKey));
        Assert.Equal(("op-f", false, false), (firecrawl.Key, firecrawl.KeyIsUsers, firecrawl.HasUserKey));
    }

    [Fact]
    public void TheSavedOrder_Wins_UnknownAndDuplicateEntriesAreDropped_MissingProvidersAreAppended()
    {
        var plan = Plan(
            Config(order: [("firecrawl", true), ("bing", true), ("FIRECRAWL", false), ("searxng", true)], tavily: "t", firecrawl: "f"),
            Operator());

        Assert.Equal(["firecrawl", "searxng", "tavily", "exa"], plan.Entries.Select(e => e.Provider));
        Assert.Equal(["firecrawl", "searxng", "tavily"], plan.ActiveOrder);
    }

    [Fact]
    public void AnEnabledProviderWithoutAnyKey_IsSkipped()
    {
        var plan = Plan(Config(order: [("tavily", true), ("searxng", true)]), Operator());

        Assert.Equal(["searxng"], plan.ActiveOrder);
        Assert.False(plan.Entries.Single(e => e.Provider == "tavily").Active);
    }

    [Fact]
    public void ASwitchedOffProvider_IsSkipped_EvenWithAKey()
    {
        var plan = Plan(Config(order: [("tavily", false), ("firecrawl", true), ("searxng", true)], tavily: "t", firecrawl: "f"), Operator());

        Assert.Equal(["firecrawl", "searxng"], plan.ActiveOrder);
    }

    [Fact]
    public void Searxng_CanBeSwitchedOff_WhileAKeyedProviderHasAKey()
    {
        var plan = Plan(Config(order: [("tavily", true), ("searxng", false)], tavily: "t"), Operator());

        Assert.Equal(["tavily"], plan.ActiveOrder);
        Assert.False(plan.SearxngForcedOn);
    }

    // The safety net (ADR 0155 d5): the key was deleted later, so the user's "SearXNG off" no longer has anything behind it.
    [Fact]
    public void KeyDeletedAndSearxngDisabled_TheChainStillContainsSearxng()
    {
        var plan = Plan(Config(order: [("tavily", true), ("searxng", false)]), Operator());

        Assert.Equal(["searxng"], plan.ActiveOrder);
        Assert.True(plan.SearxngForcedOn);
    }

    [Fact]
    public void SearxngCanBeFirst_AndKeepsItsPlace()
    {
        var plan = Plan(Config(order: [("searxng", true), ("tavily", true)], tavily: "t"), Operator());

        Assert.Equal(["searxng", "tavily"], plan.ActiveOrder);
    }

    [Fact]
    public void TheHostedSwitch_FollowsTheConfig_OnByDefault()
    {
        Assert.True(Plan(UserWebSearchConfig.Empty, Operator()).HostedClaude);
        Assert.False(Plan(Config(hosted: false), Operator()).HostedClaude);
    }

    // --- the resolver --------------------------------------------------------------------------------------------

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            BaseAddress = new Uri(name switch
            {
                TavilyWebSearch.HttpClientName => "https://api.tavily.com/",
                FirecrawlWebSearch.HttpClientName => "https://api.firecrawl.dev/",
                _ => "http://localhost:8888/",
            }),
        };
    }

    private static RecordingHttpHandler VendorStub()
    {
        var handler = new RecordingHttpHandler();
        handler.Responder = call => call.Url switch
        {
            var url when url.Contains("tavily") => RecordingHttpHandler.Json("{\"results\":[{\"url\":\"https://t.example/\",\"title\":\"T\",\"content\":\"c\"}]}"),
            var url when url.Contains("firecrawl") => RecordingHttpHandler.Json("{\"data\":{\"web\":[{\"url\":\"https://f.example/\",\"title\":\"F\",\"description\":\"d\"}]}}"),
            _ => RecordingHttpHandler.Json("{\"results\":[{\"url\":\"https://s.example/\",\"title\":\"S\",\"content\":\"c\"}]}"),
        };
        return handler;
    }

    private (UserWebSearchResolver Resolver, RecordingHttpHandler Handler, IWebSearch OperatorSearch) CreateResolver(
        WebSearchOperatorConfig? op = null)
    {
        var handler = VendorStub();
        var factory = new StubFactory(handler);
        var searxng = new SearxngWebSearch(factory.CreateClient(SearxngWebSearch.HttpClientName), NullLogger<SearxngWebSearch>.Instance);
        var operatorSearch = new InMemoryWebSearch();
        var resolver = new UserWebSearchResolver(
            Cluster.GrainFactory, Protector, op ?? Operator(), new WebSearchCooldowns(), searxng, factory, operatorSearch,
            NullLogger<FallbackWebSearch>.Instance);
        return (resolver, handler, operatorSearch);
    }

    [Fact]
    public async Task AUserWhoSavedNothing_GetsTheOperatorsSingleton_AndHostedIsOn()
    {
        var (resolver, handler, operatorSearch) = CreateResolver();

        Assert.Same(operatorSearch, await resolver.ResolveAsync("resolver-nothing-user"));
        Assert.True(await resolver.HostedClaudeAllowedAsync("resolver-nothing-user"));
        Assert.False(await resolver.AnyPublicUrlAllowedAsync("resolver-nothing-user"));
        Assert.Empty(handler.Recorded);
    }

    // The next search of a live conversation uses a saved change: the version poll invalidates the cache, nothing is rebuilt at activation.
    [Fact]
    public async Task ASavedOrderAndKey_ApplyOnTheNextSearch_WithTheUsersOwnKey()
    {
        const string user = "resolver-order-user";
        var (resolver, handler, _) = CreateResolver();
        var grain = Cluster.GrainFactory.GetGrain<IUserWebSearchConfigGrain>(user);

        await grain.SetKeyAsync("firecrawl", Protector.Protect("user-fc-key"));
        await grain.SaveSettingsAsync([new("firecrawl", true), new("tavily", true), new("searxng", true)], hostedClaude: true, anyPublicUrl: false);
        var first = await (await resolver.ResolveAsync(user)).SearchAsync("q", 3);

        Assert.Equal("https://f.example/", first[0].Url);
        Assert.Equal("Bearer user-fc-key", handler.Recorded.Single().Authorization);

        // Order flipped while the same resolver (a live activation) is in use; tavily has no key, so searxng answers.
        await grain.SaveSettingsAsync([new("searxng", true), new("firecrawl", true)], hostedClaude: false, anyPublicUrl: true);
        var second = await (await resolver.ResolveAsync(user)).SearchAsync("q", 3);

        Assert.Equal("https://s.example/", second[0].Url);
        Assert.False(await resolver.HostedClaudeAllowedAsync(user));
        Assert.True(await resolver.AnyPublicUrlAllowedAsync(user));
    }

    [Fact]
    public async Task KeyDeletedWithSearxngDisabled_StillSearchesThroughSearxng()
    {
        const string user = "resolver-forced-user";
        var (resolver, handler, _) = CreateResolver();
        var grain = Cluster.GrainFactory.GetGrain<IUserWebSearchConfigGrain>(user);
        await grain.SetKeyAsync("tavily", Protector.Protect("k"));
        await grain.SaveSettingsAsync([new("tavily", true), new("searxng", false)], hostedClaude: true, anyPublicUrl: false);
        await grain.ClearKeyAsync("tavily");

        var results = await (await resolver.ResolveAsync(user)).SearchAsync("q", 3);

        Assert.Equal("https://s.example/", results[0].Url);
        Assert.DoesNotContain(handler.Recorded, c => c.Url.Contains("tavily"));
    }

    [Fact]
    public async Task TheOperatorKey_IsTheFallbackForAProviderTheUserHasNoKeyFor()
    {
        const string user = "resolver-fallback-user";
        var (resolver, handler, _) = CreateResolver(Operator(("tavily", "op-tavily-key")));
        await Cluster.GrainFactory.GetGrain<IUserWebSearchConfigGrain>(user)
            .SaveSettingsAsync([new("tavily", true), new("searxng", true)], hostedClaude: true, anyPublicUrl: false);

        await (await resolver.ResolveAsync(user)).SearchAsync("q", 3);

        Assert.Equal("Bearer op-tavily-key", handler.Recorded.Single().Authorization);
    }

    [Fact]
    public async Task TwoUsers_AreIsolated()
    {
        var (resolver, handler, _) = CreateResolver();
        await Cluster.GrainFactory.GetGrain<IUserWebSearchConfigGrain>("resolver-iso-a").SetKeyAsync("tavily", Protector.Protect("a-key"));
        await Cluster.GrainFactory.GetGrain<IUserWebSearchConfigGrain>("resolver-iso-a")
            .SaveSettingsAsync([new("tavily", true), new("searxng", true)], hostedClaude: true, anyPublicUrl: false);
        await Cluster.GrainFactory.GetGrain<IUserWebSearchConfigGrain>("resolver-iso-b")
            .SaveSettingsAsync([new("tavily", true), new("searxng", true)], hostedClaude: true, anyPublicUrl: false);

        await (await resolver.ResolveAsync("resolver-iso-a")).SearchAsync("q", 3);
        await (await resolver.ResolveAsync("resolver-iso-b")).SearchAsync("q", 3);

        Assert.Equal(["Bearer a-key", null], handler.Recorded.Select(c => c.Authorization));
    }

    // --- the page reader (ADR 0160) ------------------------------------------------------------------------------

    private sealed class PageFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            BaseAddress = new Uri(name.Contains("tavily") ? "https://api.tavily.com/" : "https://api.firecrawl.dev/"),
        };
    }

    private (UserWebSearchResolver Resolver, RecordingHttpHandler Handler) CreatePageResolver(IWebPageReader? operatorReader = null)
    {
        var handler = new RecordingHttpHandler();
        handler.Responder = call => call.Url.Contains("tavily")
            ? RecordingHttpHandler.Json("{\"results\":[{\"url\":\"u\",\"title\":\"T\",\"raw_content\":\"tavily text\"}]}")
            : RecordingHttpHandler.Json("{\"success\":true,\"data\":{\"markdown\":\"firecrawl text\",\"metadata\":{\"title\":\"F\"}}}");
        var factory = new PageFactory(handler);
        var searxng = new SearxngWebSearch(factory.CreateClient(SearxngWebSearch.HttpClientName), NullLogger<SearxngWebSearch>.Instance);
        var resolver = new UserWebSearchResolver(
            Cluster.GrainFactory, Protector, Operator(), new WebSearchCooldowns(), searxng, factory, new InMemoryWebSearch(),
            NullLogger<FallbackWebSearch>.Instance, operatorReader);
        return (resolver, handler);
    }

    [Fact]
    public async Task PageReader_VersionZero_IsTheOperatorsReader_OrNull()
    {
        var operatorReader = new InMemoryWebPageReader();

        Assert.Same(operatorReader, await CreatePageResolver(operatorReader).Resolver.ResolvePageReaderAsync("page-nothing-user"));
        Assert.Null(await CreatePageResolver().Resolver.ResolvePageReaderAsync("page-nothing-user"));
    }

    [Fact]
    public async Task PageReader_SearxngOnlyPlan_IsNull()
    {
        const string user = "page-searxng-user";
        var (resolver, _) = CreatePageResolver();
        await Cluster.GrainFactory.GetGrain<IUserWebSearchConfigGrain>(user)
            .SaveSettingsAsync([new("searxng", true)], hostedClaude: true, anyPublicUrl: false);

        Assert.Null(await resolver.ResolvePageReaderAsync(user));
    }

    [Fact]
    public async Task PageReader_UserKey_GivesAReader_AndTheUsersOrderIsRespected_AndCachedByVersion()
    {
        const string user = "page-order-user";
        var (resolver, handler) = CreatePageResolver();
        var grain = Cluster.GrainFactory.GetGrain<IUserWebSearchConfigGrain>(user);
        await grain.SetKeyAsync("tavily", Protector.Protect("t-key"));
        await grain.SetKeyAsync("firecrawl", Protector.Protect("f-key"));
        await grain.SaveSettingsAsync([new("firecrawl", true), new("tavily", true), new("searxng", true)], hostedClaude: true, anyPublicUrl: false);

        var first = await resolver.ResolvePageReaderAsync(user);

        Assert.NotNull(first);
        Assert.Same(first, await resolver.ResolvePageReaderAsync(user));
        Assert.Equal("firecrawl text", (await first.ReadAsync("https://example.com/")).Text);
        Assert.Contains("firecrawl", handler.Recorded.Single().Url);

        await grain.SaveSettingsAsync([new("tavily", true), new("firecrawl", true), new("searxng", true)], hostedClaude: true, anyPublicUrl: false);
        var second = await resolver.ResolvePageReaderAsync(user);

        Assert.NotSame(first, second);
        Assert.Equal("tavily text", (await second!.ReadAsync("https://example.com/")).Text);
    }
}
