using System.Text.Json;
using Agent42.Agents;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agent42.Tests;

/// <summary>
/// The chat's canvas tools (plan canvas-chat-push), driven through their <see cref="AIFunction"/>s inside a <see cref="TurnContext"/>
/// (rule 6) over the recording <see cref="FakeCanvasWriter"/>: the author, the short link result, the refusals that write nothing, the
/// per-turn cap, and the missing port. The real service's ownership and limits are pinned in <c>CanvasWriterAdapterTests</c>.
/// </summary>
public sealed class CanvasToolTests
{
    private static readonly object TextPush = new { canvasId = "canvas-1", kind = "text", title = "Note", content = "hello" };

    private static CanvasTools Tools(ICanvasWriter? writer, string conversation = "c", string? agentName = "Ada")
        => new(writer, NullLogger.Instance, $"u/{conversation}", "u", conversation, () => agentName);

    private static AIFunction Fn(CanvasTools tools, string name) => (AIFunction)tools.Functions().Single(f => f.Name == name);

    private static TurnContext Chat(bool ephemeral = false) => TurnContext.ForChat(ephemeral, interactive: true, broker: null);

    private static TurnContext BackgroundRun() => TurnContext.ForChat(false, false, null, backgroundRunMaxToolIterations: 5);

    private static async Task<string> CallAsync(CanvasTools tools, TurnContext turn, string name, object args)
        => (await TurnContext.RunInAsync(turn, async () => await Fn(tools, name).InvokeAsync(ToArguments(args))))!.ToString()!;

    private static AIFunctionArguments ToArguments(object args)
    {
        var arguments = new AIFunctionArguments();
        foreach (var property in JsonSerializer.SerializeToElement(args).EnumerateObject())
        {
            arguments[property.Name] = property.Value.Clone();
        }

        return arguments;
    }

    [Fact]
    public void Functions_AreTheThreeNamedTools_WithTheSharedDescriptions()
    {
        var functions = Tools(new FakeCanvasWriter()).Functions().Cast<AIFunction>().ToDictionary(f => f.Name, f => f.Description);

        Assert.Equal(["canvas_list", "canvas_push", "canvas_update"], functions.Keys.Order());
        Assert.Equal(CanvasToolDescriptions.ChatList, functions[CanvasToolLimits.ListToolName]);
        Assert.Equal(CanvasToolDescriptions.ChatPush, functions[CanvasToolLimits.PushToolName]);
        Assert.Equal(CanvasToolDescriptions.ChatUpdate, functions[CanvasToolLimits.UpdateToolName]);
    }

    [Fact]
    public void Descriptions_ShareTheKindExamplesWithTheMcpSurface_AndOfferNoImageOrHtml()
    {
        Assert.Contains(CanvasToolDescriptions.KindExamples, CanvasToolDescriptions.CanvasAddWidget, StringComparison.Ordinal);
        Assert.Contains(CanvasToolDescriptions.KindExamples, CanvasToolDescriptions.ChatPush, StringComparison.Ordinal);
        Assert.Contains(CanvasToolDescriptions.LimitsText, CanvasToolDescriptions.ChatPush, StringComparison.Ordinal);
        Assert.DoesNotContain("imageBase64", CanvasToolDescriptions.ChatPush, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", CanvasToolDescriptions.ChatPush, StringComparison.Ordinal);
        Assert.Contains($"{CanvasToolLimits.MaxPushesPerTurn} pushes per turn", CanvasToolDescriptions.ChatPush, StringComparison.Ordinal);
    }

    // The strings the model reads must not describe the old bounded strip.
    [Fact]
    public void Descriptions_NoLongerDescribeATwelveColumnGrid()
    {
        Assert.DoesNotContain("12-column", CanvasToolDescriptions.CanvasAddWidget, StringComparison.Ordinal);
        Assert.DoesNotContain("12-column", CanvasToolDescriptions.CanvasGet, StringComparison.Ordinal);
        Assert.Contains("negative", CanvasToolDescriptions.CanvasAddWidget, StringComparison.Ordinal);
    }

    // AC1 + AC2: the author is the chat (id from the grain key, name a label), and the result is short text with the link, never the body.
    [Fact]
    public async Task Push_AttributesTheChat_AndReturnsAShortLinkNeverTheBody()
    {
        var writer = new FakeCanvasWriter();
        var body = new string('x', 6000);

        var result = await CallAsync(Tools(writer, "conv-1"), Chat(), "canvas_push",
            new { canvasId = "canvas-1", kind = "markdown", title = "Report", content = body });

        var push = Assert.Single(writer.Pushes);
        Assert.Equal(("u", "canvas-1", "markdown", "Report", body), (push.UserId, push.CanvasId, push.Kind, push.Title, push.Content));
        Assert.Equal(new CanvasAuthor("chat:conv-1", "Ada", CanvasAuthorKind.Chat), push.Author);
        Assert.Contains("/canvas/?c=canvas-1&w=widget-1", result, StringComparison.Ordinal);
        Assert.Contains("rev 1", result, StringComparison.Ordinal);
        Assert.DoesNotContain("xxxx", result, StringComparison.Ordinal);
        Assert.True(result.Length < 300, result);
    }

    [Fact]
    public async Task Push_AMetric_IsAcceptedFromAChat()
    {
        var writer = new FakeCanvasWriter();
        const string content = "{\"label\":\"Tests failing\",\"value\":3,\"trend\":[9,5,3]}";

        var result = await CallAsync(Tools(writer), Chat(), "canvas_push",
            new { canvasId = "canvas-1", kind = "metric", title = "Tests", content });

        var push = Assert.Single(writer.Pushes);
        Assert.Equal(("metric", content), (push.Kind, push.Content));
        Assert.Contains("/canvas/?c=canvas-1&w=widget-1", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Push_ACodeWidget_IsAcceptedFromAChat()
    {
        var writer = new FakeCanvasWriter();
        const string content = "{\"language\":\"csharp\",\"code\":\"var x = 1;\",\"filename\":\"Program.cs\"}";

        var result = await CallAsync(Tools(writer), Chat(), "canvas_push",
            new { canvasId = "canvas-1", kind = "code", title = "Change", content });

        var push = Assert.Single(writer.Pushes);
        Assert.Equal(("code", content), (push.Kind, push.Content));
        Assert.Contains("/canvas/?c=canvas-1&w=widget-1", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Push_AChecklist_IsAcceptedFromAChat()
    {
        var writer = new FakeCanvasWriter();
        const string content = "{\"title\":\"Release\",\"items\":[{\"text\":\"Run tests\",\"state\":\"done\"},{\"text\":\"Deploy\",\"state\":\"doing\"}]}";

        var result = await CallAsync(Tools(writer), Chat(), "canvas_push",
            new { canvasId = "canvas-1", kind = "checklist", title = "Release", content });

        var push = Assert.Single(writer.Pushes);
        Assert.Equal(("checklist", content), (push.Kind, push.Content));
        Assert.Contains("/canvas/?c=canvas-1&w=widget-1", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Push_ALog_IsAcceptedFromAChat()
    {
        var writer = new FakeCanvasWriter();
        const string content = "started build\ntests 120/400";

        var result = await CallAsync(Tools(writer), Chat(), "canvas_push",
            new { canvasId = "canvas-1", kind = "log", title = "Run", content });

        var push = Assert.Single(writer.Pushes);
        Assert.Equal(("log", content), (push.Kind, push.Content));
        Assert.Contains("/canvas/?c=canvas-1&w=widget-1", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Author_FallsBackToChat_WhenTheAgentHasNoName()
    {
        var writer = new FakeCanvasWriter();

        await CallAsync(Tools(writer, agentName: null), Chat(), "canvas_push", TextPush);

        Assert.Equal("Chat", Assert.Single(writer.Pushes).Author.Name);
    }

    // Widget expiry (ADR 0166 amendment): the chat tools pass expireAfterHours through, a lifetime-only update is allowed, and the default is none.
    [Fact]
    public async Task ExpireAfterHours_IsPassedThrough_AndALifetimeOnlyUpdateIsAllowed()
    {
        var writer = new FakeCanvasWriter();
        var chat = Tools(writer);

        await CallAsync(chat, Chat(), "canvas_push", TextPush);
        await CallAsync(chat, Chat(), "canvas_push", new { canvasId = "canvas-1", kind = "text", title = "Run", content = "x", expireAfterHours = 6 });
        var only = await CallAsync(chat, Chat(), "canvas_update", new { canvasId = "canvas-1", widgetId = "widget-2", expireAfterHours = 0 });
        var nothing = await CallAsync(chat, Chat(), "canvas_update", new { canvasId = "canvas-1", widgetId = "widget-2" });
        var withAppend = await CallAsync(chat, Chat(), "canvas_update", new { canvasId = "canvas-1", widgetId = "widget-2", append = "a", expireAfterHours = 3 });

        Assert.Equal([0, 6], writer.Pushes.Select(p => p.ExpireAfterHours));
        Assert.StartsWith("Updated widget widget-2", only, StringComparison.Ordinal);
        var update = Assert.Single(writer.Updates);
        Assert.Equal((null, null, 0), (update.Title, update.Content, update.ExpireAfterHours));
        Assert.StartsWith("Nothing to update", nothing, StringComparison.Ordinal);
        Assert.Contains("on its own", withAppend, StringComparison.Ordinal);
        Assert.Contains("expireAfterHours", CanvasToolDescriptions.ChatPush, StringComparison.Ordinal);
        Assert.Contains("expireAfterHours", CanvasToolDescriptions.ChatUpdate, StringComparison.Ordinal);
        Assert.Contains("never, the widget stays until removed", CanvasToolDescriptions.ExpireAfterHoursArg, StringComparison.Ordinal);
    }

    // Tags (ADR 0166 amendment): push and update pass tags through, a tags-only update is allowed, append cannot be combined, a combined
    // update whose tags the owner locked still lands and carries the note, and a write counts once against the per-turn cap.
    [Fact]
    public async Task Chat_Tags_ArePassedThrough_NotedWhenLocked_AndCountOnce()
    {
        var writer = new FakeCanvasWriter();
        var chat = Tools(writer);
        var turn = Chat();

        await CallAsync(chat, turn, "canvas_push", new { canvasId = "canvas-1", kind = "text", title = "Run", content = "x", tags = new[] { "ops", "ci" } });
        var only = await CallAsync(chat, turn, "canvas_update", new { canvasId = "canvas-1", widgetId = "widget-1", tags = new[] { "docs" } });
        var cleared = await CallAsync(chat, turn, "canvas_update", new { canvasId = "canvas-1", widgetId = "widget-1", tags = Array.Empty<string>() });
        var withAppend = await CallAsync(chat, turn, "canvas_update", new { canvasId = "canvas-1", widgetId = "widget-1", append = "a", tags = new[] { "x" } });
        writer.TagsNote = "Tags not changed: the owner set them.";
        var locked = await CallAsync(chat, turn, "canvas_update", new { canvasId = "canvas-1", widgetId = "widget-1", content = "fresh", tags = new[] { "agent" } });

        Assert.Equal(["ops", "ci"], Assert.Single(writer.Pushes).Tags);
        Assert.StartsWith("Updated widget widget-1", only, StringComparison.Ordinal);
        Assert.Equal([["docs"], [], null], writer.Updates.Select(u => u.Tags?.ToArray()));
        Assert.StartsWith("Updated widget widget-1", cleared, StringComparison.Ordinal);
        Assert.Contains("on its own", withAppend, StringComparison.Ordinal);
        Assert.Contains("fresh", writer.Updates.Last().Content);
        Assert.EndsWith("Tags not changed: the owner set them.", locked, StringComparison.Ordinal);
        Assert.Equal(4, turn.CanvasWrites);
    }

    // AC1: two chats and a stored-agent-style author. B (and the agent) cannot update A's widget, and A cannot update the agent's.
    [Fact]
    public async Task Update_ChangesOnlyTheSameChatsWidgets()
    {
        var writer = new FakeCanvasWriter();
        var chatA = Tools(writer, "a");
        var chatB = Tools(writer, "b");
        await CallAsync(chatA, Chat(), "canvas_push", TextPush);
        var agentWidget = (await writer.PushAsStoredAgentAsync()).WidgetId!;

        var byB = await CallAsync(chatB, Chat(), "canvas_update", new { canvasId = "canvas-1", widgetId = "widget-1", content = "hijack" });
        var ofAgent = await CallAsync(chatA, Chat(), "canvas_update", new { canvasId = "canvas-1", widgetId = agentWidget, content = "hijack" });
        var byA = await CallAsync(chatA, Chat(), "canvas_update", new { canvasId = "canvas-1", widgetId = "widget-1", content = "fresh" });

        Assert.Contains("refused", byB, StringComparison.Ordinal);
        Assert.Contains("refused", ofAgent, StringComparison.Ordinal);
        Assert.StartsWith("Updated widget widget-1 (rev 2)", byA, StringComparison.Ordinal);
        var update = Assert.Single(writer.Updates);
        Assert.Equal(("chat:a", "fresh"), (update.Author.Id, update.Content));
    }

    // ADR 0166 amendment (log append): the chat adds lines through the port, to its own widgets only, on its own, counted toward the cap.
    [Fact]
    public async Task Append_GoesThroughThePort_ForTheSameChatsWidgetsOnly()
    {
        var writer = new FakeCanvasWriter();
        var chatA = Tools(writer, "a");
        var chatB = Tools(writer, "b");
        await CallAsync(chatA, Chat(), "canvas_push", new { canvasId = "canvas-1", kind = "log", title = "Run", content = "start" });

        var byB = await CallAsync(chatB, Chat(), "canvas_update", new { canvasId = "canvas-1", widgetId = "widget-1", append = "hijack" });
        var byA = await CallAsync(chatA, Chat(), "canvas_update", new { canvasId = "canvas-1", widgetId = "widget-1", append = "line 2\nline 3" });

        Assert.Contains("refused", byB, StringComparison.Ordinal);
        Assert.StartsWith("Appended to widget widget-1 (rev 2)", byA, StringComparison.Ordinal);
        var append = Assert.Single(writer.Appends);
        Assert.Equal(("chat:a", "line 2\nline 3"), (append.Author.Id, append.Text));
        Assert.Empty(writer.Updates);
    }

    [Fact]
    public async Task Append_WithContentOrATitle_IsRefusedBeforeThePort_AndCountsTowardTheCap()
    {
        var writer = new FakeCanvasWriter();
        var tools = Tools(writer);
        var turn = Chat();
        await CallAsync(tools, turn, "canvas_push", new { canvasId = "canvas-1", kind = "log", title = "Run", content = "start" });

        var withContent = await CallAsync(tools, turn, "canvas_update", new { canvasId = "canvas-1", widgetId = "widget-1", content = "x", append = "y" });
        var withTitle = await CallAsync(tools, turn, "canvas_update", new { canvasId = "canvas-1", widgetId = "widget-1", title = "t", append = "y" });
        Assert.Contains("on its own", withContent, StringComparison.Ordinal);
        Assert.Contains("on its own", withTitle, StringComparison.Ordinal);
        Assert.Empty(writer.Appends);

        for (var i = 0; i < CanvasToolLimits.MaxPushesPerTurn - 1; i++)
        {
            Assert.StartsWith("Appended", await CallAsync(tools, turn, "canvas_update", new { canvasId = "canvas-1", widgetId = "widget-1", append = "l" + i }), StringComparison.Ordinal);
        }

        var over = await CallAsync(tools, turn, "canvas_update", new { canvasId = "canvas-1", widgetId = "widget-1", append = "more" });
        Assert.Contains("the limit", over, StringComparison.Ordinal);
        Assert.Equal(CanvasToolLimits.MaxPushesPerTurn - 1, writer.Appends.Count);
    }

    [Fact]
    public async Task Update_WithNothingToChange_IsRefusedBeforeThePort()
    {
        var writer = new FakeCanvasWriter();

        var result = await CallAsync(Tools(writer), Chat(), "canvas_update", new { canvasId = "canvas-1", widgetId = "widget-1" });

        Assert.Contains("Nothing to update", result, StringComparison.Ordinal);
        Assert.Empty(writer.Updates);
    }

    // AC3: each refusal says why, in text, and writes nothing.
    [Theory]
    [InlineData("html")]
    [InlineData("image")]
    [InlineData("map")]
    [InlineData("question")]
    [InlineData("HTML")]
    public async Task Push_RefusesHtmlAndImage_WritingNothing(string kind)
    {
        var writer = new FakeCanvasWriter();

        var result = await CallAsync(Tools(writer), Chat(), "canvas_push",
            new { canvasId = "canvas-1", kind, title = "t", content = "<h1>hi</h1>" });

        Assert.Contains("can't push", result, StringComparison.Ordinal);
        Assert.Contains("markdown, text, status, url, table, chart, diagram", result, StringComparison.Ordinal);
        Assert.Empty(writer.Pushes);
    }

    [Theory]
    [InlineData("hologram")]
    [InlineData("3")]
    [InlineData("")]
    public async Task Push_RefusesAnUnknownKind_WritingNothing(string kind)
    {
        var writer = new FakeCanvasWriter();

        var result = await CallAsync(Tools(writer), Chat(), "canvas_push", new { canvasId = "canvas-1", kind, title = "t", content = "x" });

        Assert.Contains("Unknown widget kind", result, StringComparison.Ordinal);
        Assert.Empty(writer.Pushes);
    }

    [Theory]
    [InlineData("canvas_list")]
    [InlineData("canvas_push")]
    [InlineData("canvas_update")]
    public async Task Incognito_IsRefused_WritingNothing(string tool)
    {
        var writer = new FakeCanvasWriter();

        var result = await CallAsync(Tools(writer), Chat(ephemeral: true), tool, ArgsFor(tool));

        Assert.Contains("incognito", result, StringComparison.Ordinal);
        Assert.Empty(writer.Pushes);
        Assert.Empty(writer.Updates);
    }

    [Fact]
    public async Task OutsideARun_TheClosedContextFailsClosed()
    {
        var writer = new FakeCanvasWriter();

        var result = (await Fn(Tools(writer), "canvas_push").InvokeAsync(ToArguments(TextPush)))!.ToString()!;

        Assert.Contains("incognito", result, StringComparison.Ordinal);
        Assert.Empty(writer.Pushes);
    }

    // AC7: a host with no port says so instead of throwing.
    [Theory]
    [InlineData("canvas_list")]
    [InlineData("canvas_push")]
    [InlineData("canvas_update")]
    public async Task MissingPort_ReportsUnavailable(string tool)
    {
        var result = await CallAsync(Tools(writer: null), Chat(), tool, ArgsFor(tool));

        Assert.Equal("Canvas is not available on this host.", result);
    }

    [Fact]
    public async Task List_ShowsIdsAndTitles_OrTheEmptyHint()
    {
        var writer = new FakeCanvasWriter();

        var listed = await CallAsync(Tools(writer), Chat(), "canvas_list", new { });

        Assert.Contains("canvas-1: Board", listed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriterRefusalAndFailure_AreTextForTheModel_AndDoNotUseUpTheTurnBudget()
    {
        var writer = new FakeCanvasWriter { NextError = "Canvas not found." };
        var tools = Tools(writer);
        var turn = Chat();

        var refused = await CallAsync(tools, turn, "canvas_push", TextPush);
        writer.NextError = null;
        writer.Throws = new InvalidOperationException("boom");
        var failed = await CallAsync(tools, turn, "canvas_push", TextPush);

        Assert.Equal("The canvas refused it: Canvas not found.", refused);
        Assert.Contains("could not push a widget: boom", failed, StringComparison.Ordinal);
        Assert.Equal(0, turn.CanvasWrites);
    }

    // AC4: the cap is per turn, counts pushes and updates, and is refused with a clear text once reached.
    [Fact]
    public async Task Cap_HoldsPerTurn_AndCountsUpdatesToo()
    {
        var writer = new FakeCanvasWriter();
        var tools = Tools(writer);
        var turn = Chat();

        for (var i = 0; i < CanvasToolLimits.MaxPushesPerTurn - 1; i++)
        {
            Assert.StartsWith("Pushed", await CallAsync(tools, turn, "canvas_push", TextPush), StringComparison.Ordinal);
        }

        Assert.StartsWith("Updated", await CallAsync(tools, turn, "canvas_update", new { canvasId = "canvas-1", widgetId = "widget-1", title = "t2" }), StringComparison.Ordinal);
        var over = await CallAsync(tools, turn, "canvas_push", TextPush);
        var overUpdate = await CallAsync(tools, turn, "canvas_update", new { canvasId = "canvas-1", widgetId = "widget-1", title = "t3" });

        Assert.Contains("the limit", over, StringComparison.Ordinal);
        Assert.Contains("the limit", overUpdate, StringComparison.Ordinal);
        Assert.Equal(CanvasToolLimits.MaxPushesPerTurn - 1, writer.Pushes.Count);
        Assert.Single(writer.Updates);
        // Reading stays possible once the write budget is spent.
        Assert.Contains("canvas-1", await CallAsync(tools, turn, "canvas_list", new { }), StringComparison.Ordinal);
    }

    // AC4: two runs in flight on ONE activation (one tool set) each have their own budget: the counter is on the run, not on the tool.
    [Fact]
    public async Task Cap_IsPerRun_TwoRunsInFlightOnOneToolSet()
    {
        var writer = new FakeCanvasWriter();
        var tools = Tools(writer);

        async Task<List<string>> RunAsync()
        {
            var turn = Chat();
            var results = new List<string>();
            for (var i = 0; i < CanvasToolLimits.MaxPushesPerTurn + 1; i++)
            {
                results.Add(await CallAsync(tools, turn, "canvas_push", TextPush));
                await Task.Yield();
            }

            return results;
        }

        var runs = await Task.WhenAll(RunAsync(), RunAsync());

        Assert.All(runs, results =>
        {
            Assert.Equal(CanvasToolLimits.MaxPushesPerTurn, results.Count(r => r.StartsWith("Pushed", StringComparison.Ordinal)));
            Assert.Contains("the limit", results[^1], StringComparison.Ordinal);
        });
        Assert.Equal(CanvasToolLimits.MaxPushesPerTurn * 2, writer.Pushes.Count);
    }

    // AC4: a background run is a TurnContext flavour with the same counter and the same incognito-free path.
    [Fact]
    public async Task BackgroundRun_Flavour_HasTheSameCap()
    {
        var writer = new FakeCanvasWriter();
        var tools = Tools(writer);
        var run = BackgroundRun();

        for (var i = 0; i < CanvasToolLimits.MaxPushesPerTurn; i++)
        {
            Assert.StartsWith("Pushed", await CallAsync(tools, run, "canvas_push", TextPush), StringComparison.Ordinal);
        }

        Assert.Contains("the limit", await CallAsync(tools, run, "canvas_push", TextPush), StringComparison.Ordinal);
        Assert.Equal(CanvasToolLimits.MaxPushesPerTurn, writer.Pushes.Count);
        Assert.Equal(CanvasToolLimits.MaxPushesPerTurn, run.CanvasWrites);
    }

    [Fact]
    public void ClosedContext_CountsNothing_AndReadsAsExhausted()
    {
        var closed = TurnContext.CurrentOrClosed;

        closed.RecordCanvasWrite();

        Assert.Equal(int.MaxValue, closed.CanvasWrites);
    }

    [Fact]
    public void WidgetLink_EscapesTheIds()
        => Assert.Equal("/canvas/?c=a%20b&w=w%2F1", CanvasToolLimits.WidgetLink("a b", "w/1"));

    private static object ArgsFor(string tool) => tool switch
    {
        "canvas_list" => new { },
        "canvas_push" => TextPush,
        _ => new { canvasId = "canvas-1", widgetId = "widget-1", content = "x" },
    };
}

internal static class FakeCanvasWriterExtensions
{
    /// <summary>A write by a stored canvas agent (Kind Agent), the way the MCP surface attributes one.</summary>
    public static Task<CanvasPushOutcome> PushAsStoredAgentAsync(this FakeCanvasWriter writer)
        => writer.PushAsync("u", new CanvasAuthor("agent-1", "Reporter", CanvasAuthorKind.Agent), "canvas-1", "text", "From an agent", "x");
}

/// <summary>The tools on the real grain: the author id comes from the grain key and the tool is selectable.</summary>
public sealed class CanvasToolGrainTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private IAgentGrain Agent(string user, string conversation) => Cluster.GrainFactory.GetGrain<IAgentGrain>($"{user}/{conversation}");

    private IEnumerable<FakeCanvasWriter> Writers()
        => Cluster.Silos.Select(silo => Cluster.GetSiloServiceProvider(silo.SiloAddress).GetRequiredService<FakeCanvasWriter>());

    private static async Task DrainAsync(IAsyncEnumerable<AgentStreamEvent> events)
    {
        await foreach (var _ in events)
        {
        }
    }

    [Fact]
    public async Task Push_ThroughTheGrain_UsesTheGrainKeyAsTheAuthorId()
    {
        var agent = Agent("canvas-grain-user", "conv-77");

        await DrainAsync(agent.ChatAsync(
            FakeChatClient.CallToolPrompt(CanvasToolLimits.PushToolName, new { canvasId = "canvas-1", kind = "text", title = "t", content = "hi" }),
            TestSiloConfigurator.DefaultModel));

        var push = Assert.Single(Writers().SelectMany(w => w.Pushes).Where(p => p.UserId == "canvas-grain-user"));
        Assert.Equal("chat:conv-77", push.Author.Id);
        Assert.Equal(CanvasAuthorKind.Chat, push.Author.Kind);
    }

    [Fact]
    public async Task Push_WithTheKeyDeselected_NeverReachesTheWriter()
    {
        var agent = Agent("canvas-grain-off-user", "conv");
        await agent.SetEnabledToolsAsync([ToolCatalog.WebSearch]);

        await DrainAsync(agent.ChatAsync(
            FakeChatClient.CallToolPrompt(CanvasToolLimits.PushToolName, new { canvasId = "canvas-1", kind = "text", title = "t", content = "hi" }),
            TestSiloConfigurator.DefaultModel));

        Assert.Empty(Writers().SelectMany(w => w.Pushes).Where(p => p.UserId == "canvas-grain-off-user"));
    }

    [Fact]
    public async Task Push_Incognito_ThroughTheGrain_WritesNothing()
    {
        var agent = Agent("canvas-grain-incognito-user", "conv");

        await DrainAsync(agent.ChatAsync(
            FakeChatClient.CallToolPrompt(CanvasToolLimits.PushToolName, new { canvasId = "canvas-1", kind = "text", title = "t", content = "hi" }),
            TestSiloConfigurator.DefaultModel, null, ephemeral: true));

        Assert.Empty(Writers().SelectMany(w => w.Pushes).Where(p => p.UserId == "canvas-grain-incognito-user"));
    }
}
