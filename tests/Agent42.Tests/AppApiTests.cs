using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Agent42.Tests;

public sealed class AppApiFixture : SharedApiFixture
{
    public FakeAppRunner Runner { get; } = new();

    protected override void Configure(WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<IAppRunner>(Runner);
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddUserApps(new ConfigurationBuilder().Build());
    }
}

public sealed class AppApiTests(AppApiFixture fixture) : SharedClusterTests<AppApiFixture>(fixture)
{
    private const string Secret = "super-secret-value";

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string uri, string user, object? body = null)
    {
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Add("X-MS-CLIENT-PRINCIPAL-ID", user);
        request.Content = body is null ? null : JsonContent.Create(body);
        return await Fixture.Client.SendAsync(request);
    }

    private async Task<AppVersion> DraftAsync(string user)
    {
        var version = new AppVersion
        {
            Code = "#:package Humanizer.Core@2.14.1\nx();",
            Description = "d",
            SecretNames = ["API_KEY"],
        };
        Assert.Null(await Cluster.GrainFactory.GetGrain<IUserAppsGrain>(user).SaveDraftAsync("rates", version));
        return version;
    }

    [Fact]
    public async Task Approve_needs_the_seen_hash_and_secrets_never_come_back()
    {
        const string user = "apps-api-approve";
        var version = await DraftAsync(user);

        var stale = await SendAsync(HttpMethod.Post, "/api/apps/rates/approve", user, new { hash = "nope" });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var put = await SendAsync(HttpMethod.Put, "/api/app-secrets/API_KEY", user, new { value = Secret });
        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);
        var approve = await SendAsync(HttpMethod.Post, "/api/apps/rates/approve", user, new { hash = version.Hash });
        Assert.Equal(HttpStatusCode.NoContent, approve.StatusCode);

        var raw = await (await SendAsync(HttpMethod.Get, "/api/apps", user)).Content.ReadAsStringAsync();
        Assert.DoesNotContain(Secret, raw);
        using var doc = JsonDocument.Parse(raw);
        var approved = doc.RootElement.GetProperty("apps")[0].GetProperty("approved");
        Assert.Equal("Humanizer.Core@2.14.1", approved.GetProperty("packages")[0].GetString());
        Assert.Equal("API_KEY", doc.RootElement.GetProperty("secretNames")[0].GetString());
    }

    [Fact]
    public async Task A_test_run_hands_the_approved_version_its_secret_and_refuses_a_pending_one()
    {
        const string user = "apps-api-test";
        var version = await DraftAsync(user);
        await SendAsync(HttpMethod.Put, "/api/app-secrets/API_KEY", user, new { value = Secret });

        var pending = await (await SendAsync(HttpMethod.Post, "/api/apps/rates/test", user, new { input = "a" }))
            .Content.ReadFromJsonAsync<AppTestResponse>();
        Assert.Equal("Refused", pending!.Status);

        await SendAsync(HttpMethod.Post, "/api/apps/rates/approve", user, new { hash = version.Hash });
        var ran = await (await SendAsync(HttpMethod.Post, "/api/apps/rates/test", user, new { input = "a" }))
            .Content.ReadFromJsonAsync<AppTestResponse>();

        Assert.Equal("ran:a", ran!.Output);
        Assert.Contains(Fixture.Runner.Requests, r => r.Secrets.GetValueOrDefault("API_KEY") == Secret);
    }

    [Theory]
    [InlineData("API_KEY", "short")]
    [InlineData("PATH", "long-enough-value")]
    public async Task A_bad_secret_is_refused(string name, string value)
    {
        var response = await SendAsync(HttpMethod.Put, $"/api/app-secrets/{name}", "apps-api-bad", new { value });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task One_user_cannot_see_or_delete_anothers_app()
    {
        await DraftAsync("apps-api-owner");

        var delete = await SendAsync(HttpMethod.Delete, "/api/apps/rates", "apps-api-other");

        Assert.Equal(HttpStatusCode.NotFound, delete.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, "/api/apps/rates", "apps-api-owner")).StatusCode);
    }
}
