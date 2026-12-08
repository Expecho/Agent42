using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>
/// The /api/web-search contract (ADR 0157), hosted in-memory against a real Orleans test cluster: keys are encrypted before the
/// grain and never returned, a blank key is refused, users are isolated, and SearXNG can only be switched off behind a key.
/// </summary>
public sealed class WebSearchApiTests(SharedApiFixture fixture) : SharedClusterTests<SharedApiFixture>(fixture)
{
    private const string IdHeader = "X-MS-CLIENT-PRINCIPAL-ID";

    private HttpClient Client => Fixture.Client;

    private static HttpRequestMessage Request(HttpMethod method, string uri, string principalId, object? body = null)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Add(IdHeader, principalId);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return request;
    }

    private async Task<JsonElement> GetAsync(string user)
    {
        var response = await Client.SendAsync(Request(HttpMethod.Get, "/api/web-search", user));
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }

    private static JsonElement Provider(JsonElement view, string name) =>
        view.GetProperty("order").EnumerateArray().Single(p => p.GetProperty("provider").GetString() == name);

    [Fact]
    public async Task Get_NothingSaved_ListsEveryProviderOnTheOperatorDefaults()
    {
        var view = await GetAsync("ws-fresh-user");

        Assert.False(view.GetProperty("saved").GetBoolean());
        Assert.True(view.GetProperty("hostedClaude").GetBoolean());
        Assert.False(view.GetProperty("anyPublicUrl").GetBoolean());
        Assert.Equal(["tavily", "firecrawl", "exa", "searxng"], view.GetProperty("order").EnumerateArray().Select(p => p.GetProperty("provider").GetString()));
        Assert.False(Provider(view, "tavily").GetProperty("active").GetBoolean()); // no key
        Assert.True(Provider(view, "searxng").GetProperty("active").GetBoolean());
    }

    [Fact]
    public async Task Get_NeverReturnsAKey_AndPutKeyShowsHasKeyOnly()
    {
        const string user = "ws-key-user";
        var put = await Client.SendAsync(Request(HttpMethod.Put, "/api/web-search/keys/tavily", user, new { apiKey = "tvly-super-secret" }));
        put.EnsureSuccessStatusCode();

        var raw = await (await Client.SendAsync(Request(HttpMethod.Get, "/api/web-search", user))).Content.ReadAsStringAsync();

        Assert.DoesNotContain("tvly-super-secret", raw);
        Assert.DoesNotContain("super-secret", await put.Content.ReadAsStringAsync());
        var tavily = Provider(JsonDocument.Parse(raw).RootElement, "tavily");
        Assert.True(tavily.GetProperty("hasKey").GetBoolean());
        Assert.True(tavily.GetProperty("active").GetBoolean());
        Assert.False(tavily.TryGetProperty("apiKey", out _));
    }

    [Fact]
    public async Task AnExaKey_IsStoredAsCiphertext_AndTheViewOnlyReportsHasKey()
    {
        const string user = "ws-exa-user";
        var put = await Client.SendAsync(Request(HttpMethod.Put, "/api/web-search/keys/exa", user, new { apiKey = "exa-plain" }));
        put.EnsureSuccessStatusCode();

        var stored = await Cluster.GrainFactory.GetGrain<IUserWebSearchConfigGrain>(user).GetAsync();
        Assert.NotNull(stored.ExaKeyCiphertext);
        Assert.DoesNotContain("exa-plain", stored.ExaKeyCiphertext);
        Assert.Null(stored.TavilyKeyCiphertext);

        var view = await GetAsync(user);
        Assert.True(Provider(view, "exa").GetProperty("hasKey").GetBoolean());
        Assert.True(Provider(view, "exa").GetProperty("active").GetBoolean());
        Assert.DoesNotContain("exa-plain", view.ToString());
    }

    [Fact]
    public async Task TheStoredKey_IsCiphertext_NotThePlaintext()
    {
        const string user = "ws-cipher-user";
        await Client.SendAsync(Request(HttpMethod.Put, "/api/web-search/keys/firecrawl", user, new { apiKey = "fc-plain" }));

        var stored = await Cluster.GrainFactory.GetGrain<IUserWebSearchConfigGrain>(user).GetAsync();

        Assert.NotNull(stored.FirecrawlKeyCiphertext);
        Assert.DoesNotContain("fc-plain", stored.FirecrawlKeyCiphertext);
    }

    [Fact]
    public async Task BlankKey_IsRefused_AndKeepsTheStoredKey()
    {
        const string user = "ws-blank-user";
        await Client.SendAsync(Request(HttpMethod.Put, "/api/web-search/keys/tavily", user, new { apiKey = "k" }));

        var blank = await Client.SendAsync(Request(HttpMethod.Put, "/api/web-search/keys/tavily", user, new { apiKey = "  " }));

        Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);
        Assert.True(Provider(await GetAsync(user), "tavily").GetProperty("hasKey").GetBoolean());
    }

    [Fact]
    public async Task DeleteKey_RemovesIt()
    {
        const string user = "ws-delete-user";
        await Client.SendAsync(Request(HttpMethod.Put, "/api/web-search/keys/tavily", user, new { apiKey = "k" }));

        var delete = await Client.SendAsync(Request(HttpMethod.Delete, "/api/web-search/keys/tavily", user));

        delete.EnsureSuccessStatusCode();
        Assert.False(Provider(await GetAsync(user), "tavily").GetProperty("hasKey").GetBoolean());
    }

    [Fact]
    public async Task UnknownProvider_IsRefused_ForKeysAndForTheOrder()
    {
        var key = await Client.SendAsync(Request(HttpMethod.Put, "/api/web-search/keys/bing", "ws-unknown-user", new { apiKey = "k" }));
        var searxngKey = await Client.SendAsync(Request(HttpMethod.Put, "/api/web-search/keys/searxng", "ws-unknown-user", new { apiKey = "k" }));
        var order = await Client.SendAsync(Request(HttpMethod.Put, "/api/web-search", "ws-unknown-user",
            new { order = new[] { new { provider = "bing", enabled = true } }, hostedClaude = true }));
        var duplicate = await Client.SendAsync(Request(HttpMethod.Put, "/api/web-search", "ws-unknown-user",
            new { order = new[] { new { provider = "tavily", enabled = true }, new { provider = "Tavily", enabled = false } }, hostedClaude = true }));

        Assert.All([key, searxngKey, order, duplicate], r => Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode));
    }

    [Fact]
    public async Task SavedOrderAndHostedSwitch_RoundTrip()
    {
        const string user = "ws-order-user";
        await Client.SendAsync(Request(HttpMethod.Put, "/api/web-search/keys/firecrawl", user, new { apiKey = "f" }));

        var put = await Client.SendAsync(Request(HttpMethod.Put, "/api/web-search", user, new
        {
            order = new[] { new { provider = "searxng", enabled = true }, new { provider = "firecrawl", enabled = true } },
            hostedClaude = false,
            anyPublicUrl = true,
        }));
        put.EnsureSuccessStatusCode();

        var view = await GetAsync(user);
        Assert.True(view.GetProperty("saved").GetBoolean());
        Assert.True(view.GetProperty("anyPublicUrl").GetBoolean());
        Assert.False(view.GetProperty("hostedClaude").GetBoolean());
        Assert.Equal(["searxng", "firecrawl", "tavily", "exa"], view.GetProperty("order").EnumerateArray().Select(p => p.GetProperty("provider").GetString()));
    }

    [Fact]
    public async Task SearxngOff_IsRefused_WithoutAnEnabledKeyedProvider_AndAllowedBehindAKey()
    {
        const string user = "ws-searxng-user";
        var body = new
        {
            order = new[] { new { provider = "tavily", enabled = true }, new { provider = "searxng", enabled = false } },
            hostedClaude = true,
        };

        var refused = await Client.SendAsync(Request(HttpMethod.Put, "/api/web-search", user, body));
        await Client.SendAsync(Request(HttpMethod.Put, "/api/web-search/keys/tavily", user, new { apiKey = "k" }));
        var allowed = await Client.SendAsync(Request(HttpMethod.Put, "/api/web-search", user, body));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.False(Provider(await GetAsync(user), "searxng").GetProperty("active").GetBoolean());

        // The key is deleted later: the view says SearXNG is forced on again (the resolver does the same).
        await Client.SendAsync(Request(HttpMethod.Delete, "/api/web-search/keys/tavily", user));
        var after = await GetAsync(user);
        Assert.True(after.GetProperty("searxngForcedOn").GetBoolean());
        Assert.True(Provider(after, "searxng").GetProperty("active").GetBoolean());
    }

    [Fact]
    public async Task UsersAreIsolated()
    {
        await Client.SendAsync(Request(HttpMethod.Put, "/api/web-search/keys/tavily", "ws-iso-a", new { apiKey = "a" }));

        Assert.False(Provider(await GetAsync("ws-iso-b"), "tavily").GetProperty("hasKey").GetBoolean());
    }
}
