using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>
/// The /api/maps-key contract (ADR 0167), hosted in-memory against a real Orleans test cluster: the key is encrypted before the
/// grain and never returned, a blank or oversize key is refused, DELETE clears it, and users are isolated.
/// </summary>
public sealed class CanvasMapsKeyApiTests(SharedApiFixture fixture) : SharedClusterTests<SharedApiFixture>(fixture)
{
    private const string IdHeader = "X-MS-CLIENT-PRINCIPAL-ID";

    private HttpClient Client => Fixture.Client;

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string user, object? body = null)
    {
        var request = new HttpRequestMessage(method, "/api/maps-key");
        request.Headers.Add(IdHeader, user);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return Client.SendAsync(request);
    }

    private static async Task<bool> HasKeyAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("hasKey").GetBoolean();
    }

    [Fact]
    public async Task Get_NothingSaved_ReportsNoKey()
    {
        Assert.False(await HasKeyAsync(await SendAsync(HttpMethod.Get, "maps-fresh-user")));
    }

    [Fact]
    public async Task Put_StoresEncrypted_NeverEchoes_AndHasKeyFlips()
    {
        const string user = "maps-key-user";
        var put = await SendAsync(HttpMethod.Put, user, new { apiKey = "  AIza-super-secret  " });
        var putBody = await put.Content.ReadAsStringAsync();
        Assert.True(await HasKeyAsync(put));

        var raw = await (await SendAsync(HttpMethod.Get, user)).Content.ReadAsStringAsync();

        Assert.DoesNotContain("super-secret", putBody);
        Assert.DoesNotContain("super-secret", raw);
        Assert.Equal("""{"hasKey":true}""", raw);

        var stored = await Cluster.GrainFactory.GetGrain<IUserMapsConfigGrain>(user).GetAsync();
        Assert.NotNull(stored.KeyCiphertext);
        Assert.DoesNotContain("super-secret", stored.KeyCiphertext);
    }

    [Fact]
    public async Task Delete_ClearsTheKey()
    {
        const string user = "maps-delete-user";
        await SendAsync(HttpMethod.Put, user, new { apiKey = "k" });

        Assert.False(await HasKeyAsync(await SendAsync(HttpMethod.Delete, user)));
        Assert.False(await HasKeyAsync(await SendAsync(HttpMethod.Get, user)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task Put_BlankKey_IsRefused(string? key)
    {
        var response = await SendAsync(HttpMethod.Put, "maps-blank-api-user", new { apiKey = key });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Put_OverlongKey_IsRefused_AndTheLimitIsAccepted()
    {
        Assert.Equal(HttpStatusCode.BadRequest,
            (await SendAsync(HttpMethod.Put, "maps-long-user", new { apiKey = new string('k', 513) })).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(HttpMethod.Put, "maps-long-user", new { apiKey = new string('k', 512) })).StatusCode);
    }

    [Fact]
    public async Task Users_AreIsolated()
    {
        await SendAsync(HttpMethod.Put, "maps-iso-api-a", new { apiKey = "a" });

        Assert.False(await HasKeyAsync(await SendAsync(HttpMethod.Get, "maps-iso-api-b")));
    }
}
