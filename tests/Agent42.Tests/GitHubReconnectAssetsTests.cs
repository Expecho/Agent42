namespace Agent42.Tests;

/// <summary>
/// Guards the frontend half of the Copilot reconnect hint (ADR 0108 amendment): the flag from <c>/api/models</c> reaches
/// the provider row and the Copilot agent dialog. Like <see cref="AgentRetentionAssetsTests"/>, source-text assertions on
/// the real <c>wwwroot</c> (no JS test runner); the rendered hint is checked manually.
/// </summary>
[Collection("StaticAssets")]
public sealed class GitHubReconnectAssetsTests(StaticAssetsServerFixture fixture)
{
    [Fact]
    public async Task GitHubReconnectHint_IsWiredInTheUi()
    {
        var html = await fixture.Client.GetStringAsync("/index.html");
        var dom = await fixture.Client.GetStringAsync("/js/dom.js");
        var models = await fixture.Client.GetStringAsync("/js/models.js");
        var providers = await fixture.Client.GetStringAsync("/js/providers.js");
        var agents = await fixture.Client.GetStringAsync("/js/agents.js");

        // The agent dialog note carries the reconnect link; dom.js exports it for agents.js.
        Assert.Contains("id=\"agentGitHubReconnectNote\"", html);
        Assert.Contains("href=\"/api/providers/github/start\"", html);
        Assert.Contains("export const agentGitHubReconnectNote", dom);

        // models.js re-draws the provider row after every catalog load; the row and the dialog read the flag.
        Assert.Contains("syncGitHubReconnect();", models);
        Assert.Contains("export function syncGitHubReconnect()", providers);
        Assert.Contains("modelsData.gitHubReconnect", providers);
        Assert.Contains("agentGitHubReconnectNote.hidden = !(copilot && modelsData.gitHubReconnect)", agents);
        Assert.Contains("GitHub rejected your sign-in", providers);
    }
}
