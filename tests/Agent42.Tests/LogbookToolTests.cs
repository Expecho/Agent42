using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.AI;

namespace Agent42.Tests;

/// <summary>The chat's <c>log_work</c> (ADR 0185): an entry on request, in the chat's own name.</summary>
public sealed class LogbookToolTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private static readonly object Report = new { title = "Chose Postgres", outcome = "done", summary = "Because of pgvector.", links = new[] { new { url = "https://example.com" } } };

    private static async Task<string> CallAsync(ILogbookWriter? writer, TurnContext turn, object args)
    {
        var arguments = new AIFunctionArguments();
        foreach (var property in JsonSerializer.SerializeToElement(args).EnumerateObject())
        {
            arguments[property.Name] = property.Value.Clone();
        }

        var tool = (AIFunction)Assert.Single(new LogbookTools(writer, "u", "c 1", () => null).Functions());
        return (await TurnContext.RunInAsync(turn, async () => await tool.InvokeAsync(arguments)))!.ToString()!;
    }

    private static TurnContext Chat(bool ephemeral = false) => TurnContext.ForChat(ephemeral, interactive: true, broker: null);

    [Fact]
    public async Task AnEntry_IsTheChats_AndTheReplyIsShort()
    {
        var logbook = new RecordingLogbook();

        var reply = await CallAsync(logbook, Chat(), Report);

        Assert.StartsWith("Logged. Link for the user: /office/?view=logbook&log=", reply, StringComparison.Ordinal);
        Assert.DoesNotContain("pgvector", reply, StringComparison.Ordinal);
        var (user, work) = Assert.Single(logbook.Writes);
        Assert.Equal(("u", LogbookKinds.Chat, "chat:c 1", "Chat", "c 1"), (user, work.Kind, work.AuthorId, work.Author, work.SourceConversationId));
        Assert.Equal(["https://example.com", "/?c=c%201"], work.Links.Select(l => l.Url));
    }

    [Fact]
    public async Task IncognitoAndABadReportAndAMissingLogbook_WriteNothing()
    {
        var logbook = new RecordingLogbook();

        Assert.Contains("incognito", await CallAsync(logbook, Chat(ephemeral: true), Report), StringComparison.Ordinal);
        Assert.Contains("outcome must be", await CallAsync(logbook, Chat(), new { title = "t", outcome = "great", summary = "x" }), StringComparison.Ordinal);
        Assert.Contains("not available", await CallAsync(null, Chat(), Report), StringComparison.Ordinal);
        Assert.Empty(logbook.Writes);
    }

    [Fact]
    public async Task ATurn_LogsAtMostThree()
    {
        var logbook = new RecordingLogbook();
        var turn = Chat();
        for (var i = 0; i < LogbookReport.MaxPerTurn; i++)
        {
            await CallAsync(logbook, turn, Report);
        }

        Assert.Contains("the limit", await CallAsync(logbook, turn, Report), StringComparison.Ordinal);
        Assert.Equal(LogbookReport.MaxPerTurn, logbook.Writes.Count);
        await CallAsync(logbook, Chat(), Report);
        Assert.Equal(LogbookReport.MaxPerTurn + 1, logbook.Writes.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThroughTheGrain_ItNeedsItsKey(bool selected)
    {
        var user = "logtool-" + selected;
        var agent = Cluster.GrainFactory.GetGrain<IAgentGrain>($"{user}/c1");
        await agent.SetEnabledToolsAsync([selected ? ToolCatalog.Logbook : ToolCatalog.WebSearch]);

        await foreach (var _ in agent.ChatAsync(FakeChatClient.CallToolPrompt(LogbookReport.ToolName, Report), TestSiloConfigurator.DefaultModel))
        {
        }

        var page = await LogbookReader.ReadAsync(Cluster.GrainFactory, user, new LogbookQuery(null, null, null, null, null, null, 0), null, 10);
        Assert.Equal(selected ? ["Chose Postgres"] : [], page.Entries.Select(e => e.Title));
    }

    [Fact]
    public void AnExposedAgent_NeverGetsIt()
        => Assert.DoesNotContain(ToolCatalog.Logbook, AgentToolNarrowing.WithoutOwnerScopedTools(null));
}
