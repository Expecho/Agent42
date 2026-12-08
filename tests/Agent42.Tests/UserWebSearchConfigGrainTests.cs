using Agent42.Agents;
using Orleans.Core.Internal;

namespace Agent42.Tests;

public sealed class UserWebSearchConfigGrainTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private IUserWebSearchConfigGrain Grain(string user) => Cluster.GrainFactory.GetGrain<IUserWebSearchConfigGrain>(user);

    private static IReadOnlyList<WebSearchOrderEntry> Order(params (string, bool)[] entries) =>
        [.. entries.Select(e => new WebSearchOrderEntry(e.Item1, e.Item2))];

    [Fact]
    public async Task Settings_RoundTrip_AndSurviveReactivation()
    {
        const string user = "websearch-roundtrip-user";
        var grain = Grain(user);

        var empty = await grain.GetAsync();
        Assert.Empty(empty.Order);
        Assert.False(empty.AnyPublicUrlAllowed);
        Assert.True(empty.HostedClaude);
        Assert.Equal(0, empty.Version);

        await grain.SaveSettingsAsync(Order(("firecrawl", true), ("tavily", false), ("searxng", true)), hostedClaude: false, anyPublicUrl: true);
        await grain.SetKeyAsync("tavily", "t-cipher");
        await grain.AsReference<IGrainManagementExtension>().DeactivateOnIdle();

        var stored = await Grain(user).GetAsync();
        Assert.Equal(["firecrawl", "tavily", "searxng"], stored.Order.Select(e => e.Provider));
        Assert.Equal([true, false, true], stored.Order.Select(e => e.Enabled));
        Assert.False(stored.HostedClaude);
        Assert.True(stored.AnyPublicUrlAllowed);
        Assert.Equal("t-cipher", stored.TavilyKeyCiphertext);
        Assert.Null(stored.FirecrawlKeyCiphertext);
    }

    [Fact]
    public async Task EveryWrite_BumpsTheVersion()
    {
        var grain = Grain("websearch-version-user");

        Assert.Equal(0, await grain.GetVersionAsync());
        await grain.SaveSettingsAsync(Order(("tavily", true)), hostedClaude: true, anyPublicUrl: false);
        Assert.Equal(1, await grain.GetVersionAsync());
        await grain.SetKeyAsync("firecrawl", "f");
        Assert.Equal(2, await grain.GetVersionAsync());
        await grain.ClearKeyAsync("firecrawl");
        Assert.Equal(3, await grain.GetVersionAsync());
    }

    [Fact]
    public async Task BlankKey_KeepsTheStoredKey_AndClearingAnAbsentKeyDoesNotBump()
    {
        var grain = Grain("websearch-blankkey-user");
        await grain.SetKeyAsync("tavily", "secret");

        var kept = await grain.SetKeyAsync("tavily", "");
        Assert.Equal("secret", kept.TavilyKeyCiphertext);
        Assert.Equal(1, kept.Version);

        await grain.ClearKeyAsync("firecrawl");
        Assert.Equal(1, await grain.GetVersionAsync());

        var cleared = await grain.ClearKeyAsync("tavily");
        Assert.Null(cleared.TavilyKeyCiphertext);
        Assert.Equal(2, cleared.Version);
    }

    [Fact]
    public async Task SettingKeysAndSettings_DoNotTouchEachOther()
    {
        var grain = Grain("websearch-independent-user");
        await grain.SetKeyAsync("tavily", "t");
        await grain.SaveSettingsAsync(Order(("searxng", true)), hostedClaude: false, anyPublicUrl: false);

        var config = await grain.GetAsync();
        Assert.Equal("t", config.TavilyKeyCiphertext);
        Assert.False(config.HostedClaude);
    }

    [Fact]
    public async Task UsersAreIsolated()
    {
        await Grain("websearch-iso-a").SetKeyAsync("tavily", "a-key");

        Assert.Null((await Grain("websearch-iso-b").GetAsync()).TavilyKeyCiphertext);
    }

    [Fact]
    public async Task AnyPublicUrl_IsPerUser()
    {
        await Grain("websearch-url-a").SaveSettingsAsync(Order(("tavily", true)), hostedClaude: true, anyPublicUrl: true);

        Assert.True((await Grain("websearch-url-a").GetAsync()).AnyPublicUrlAllowed);
        Assert.False((await Grain("websearch-url-b").GetAsync()).AnyPublicUrlAllowed);
    }

    [Fact]
    public async Task SetKey_RefusesAProviderWithoutAKey() =>
        await Assert.ThrowsAsync<ArgumentException>(() => Grain("websearch-nokey-user").SetKeyAsync("searxng", "x"));
}
