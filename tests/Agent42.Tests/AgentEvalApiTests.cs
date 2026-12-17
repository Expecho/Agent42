using System.Net;
using System.Net.Http.Json;
using Agent42.Agents;
using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>The owner endpoints for per-agent evals (ADR 0172).</summary>
public sealed class AgentEvalApiTests(AgentApiFixture fixture) : SharedClusterTests<AgentApiFixture>(fixture)
{
    private HttpClient Client => Fixture.Client;

    private static EvalCase Case(string name, string prompt = "hi", params EvalAssertion[] assertions)
        => new("", name, prompt, assertions.ToList());

    private async Task<string> CreateAgentAsync(string? principal = null, string? kind = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/agents")
        {
            Content = JsonContent.Create(new AgentUpsertRequest("Evaled", "", TestSiloConfigurator.DefaultModel, "sys", Kind: kind)),
        };
        if (principal is not null)
        {
            request.Headers.Add("X-MS-CLIENT-PRINCIPAL-ID", principal);
        }

        using var response = await Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AgentSaveResponse>())!.Agent.Id;
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string? principal, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (principal is not null)
        {
            request.Headers.Add("X-MS-CLIENT-PRINCIPAL-ID", principal);
        }

        return Client.SendAsync(request);
    }

    [Fact]
    public async Task Evals_PutThenGet_RoundTripsAndReportsLimits()
    {
        var id = await CreateAgentAsync();

        using var put = await Client.PutAsJsonAsync($"/api/agents/{id}/evals",
            new EvalCasesRequest([Case("one", "hello", new EvalAssertion("answerContains", Value: "Hello"))]));
        put.EnsureSuccessStatusCode();

        var got = (await Client.GetFromJsonAsync<EvalCasesResponse>($"/api/agents/{id}/evals"))!;
        var stored = Assert.Single(got.Cases);
        Assert.Equal("one", stored.Name);
        Assert.False(string.IsNullOrEmpty(stored.Id));
        Assert.Equal(EvalLimits.MaxCasesPerAgent, got.Limits.MaxCases);
        Assert.Contains("toolCalled", got.AssertionKinds);
    }

    // AC8: caps answer 400 with the reason and change nothing.
    [Fact]
    public async Task Evals_Caps_RefuseWithA400()
    {
        var id = await CreateAgentAsync();
        var tooMany = Enumerable.Range(0, EvalLimits.MaxCasesPerAgent + 1).Select(i => Case($"c{i}")).ToList();

        using var response = await Client.PutAsJsonAsync($"/api/agents/{id}/evals", new EvalCasesRequest(tooMany));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty((await Client.GetFromJsonAsync<EvalCasesResponse>($"/api/agents/{id}/evals"))!.Cases);
    }

    // AC10: another user's agent is a 404 on all three routes.
    [Fact]
    public async Task Evals_OtherUser_404()
    {
        var id = await CreateAgentAsync(principal: "eval-owner");

        using var get = await SendAsync(HttpMethod.Get, $"/api/agents/{id}/evals", "eval-stranger");
        using var put = await SendAsync(HttpMethod.Put, $"/api/agents/{id}/evals", "eval-stranger", new EvalCasesRequest([Case("x")]));
        using var run = await SendAsync(HttpMethod.Post, $"/api/agents/{id}/evals/run", "eval-stranger", new EvalRunRequestBody());

        Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.NotFound), (get.StatusCode, put.StatusCode, run.StatusCode));
    }

    // AC10: the routes are session-only. They are not on the public (key-gated) list, so Easy Auth / the auth gate
    // protects them and a key holder never reaches them.
    [Theory]
    [InlineData("/api/agents/a/evals")]
    [InlineData("/api/agents/a/evals/run")]
    public void Evals_AreNotPublicPaths(string path) => Assert.False(PublicPaths.IsPublic(path));

    [Fact]
    public async Task Evals_Run_ReportsAPassRate()
    {
        var id = await CreateAgentAsync();
        await Client.PutAsJsonAsync($"/api/agents/{id}/evals",
            new EvalCasesRequest([Case("greets", "hello there", new EvalAssertion("answerContains", Value: "Hello"))]));

        using var response = await Client.PostAsJsonAsync($"/api/agents/{id}/evals/run", new EvalRunRequestBody(Repeats: 2));

        response.EnsureSuccessStatusCode();
        var report = (await response.Content.ReadFromJsonAsync<EvalRunReport>())!;
        var c = Assert.Single(report.Cases);
        Assert.Equal((2, 2), (c.Runs, c.Passes));
    }

    [Fact]
    public async Task Evals_Run_CopilotAgent_IsRefusedWith400()
    {
        var id = await CreateAgentAsync(kind: AgentKinds.Copilot);
        await Client.PutAsJsonAsync($"/api/agents/{id}/evals", new EvalCasesRequest([Case("x")]));

        using var response = await Client.PostAsJsonAsync($"/api/agents/{id}/evals/run", new EvalRunRequestBody());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Copilot", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Evals_Run_BadRepeats_Is400()
    {
        var id = await CreateAgentAsync();

        using var response = await Client.PostAsJsonAsync($"/api/agents/{id}/evals/run", new EvalRunRequestBody(Repeats: 99));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
