using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agent42.Tests;

/// <summary>The fleet's own tool catalog (ADR 0097): selection gating, MCP wrapping, web tool registration.</summary>
public class FleetToolCatalogTests
{
    private static readonly ScriptedFleetInteraction Interaction = new();

    private static FleetToolCatalog Catalog(IGrainFactory? grains = null)
        => new(grains!, NullLogger<FleetToolCatalog>.Instance, new InMemoryWebSearch());

    private static AIFunction Tool(string name) => AIFunctionFactory.Create(() => $"{name} ran", name);

    private static readonly McpServerTools ServerOne = new("s1", [Tool("alpha"), Tool("beta")], ServerName: "One", InteractiveOAuth: true);
    private static readonly McpServerTools ServerTwo = new("s2", [Tool("gamma")], ServerName: "Two");

    [Fact]
    public void McpTools_GatedBySelection()
    {
        var tools = Catalog().Build([ToolCatalog.McpToolKey("s1", "alpha")], "", [ServerOne, ServerTwo], Interaction);

        Assert.Equal(["alpha"], tools.Select(t => t.Name));
    }

    [Fact]
    public void McpTools_ServerKeyEnablesAllItsTools()
    {
        var tools = Catalog().Build([ToolCatalog.McpServerKey("s2"), ToolCatalog.WebSearch], "", [ServerOne, ServerTwo], Interaction);

        Assert.Equal(["web_search", "gamma"], tools.Select(t => t.Name));
    }

    /// <summary>ADR 0099: the task's override wins over a default that allows web search.</summary>
    [Fact]
    public async Task BuildAsync_Override_BeatsProfileDefault()
    {
        var profile = FakeProfileGrainFactory.Create([ToolCatalog.WebSearch]);

        var fromDefault = await Catalog(profile.Factory).BuildAsync("alice", "", null, Interaction, default);
        var overridden = await Catalog(profile.Factory).BuildAsync("alice", "", ["mcp:s1"], Interaction, default);

        Assert.Equal(["web_search"], fromDefault.Select(t => t.Name));
        Assert.Empty(overridden);
    }

    /// <summary>The override path never reads the profile: this catalog has no grain factory at all.</summary>
    [Fact]
    public async Task BuildAsync_Override_SkipsProfileRead()
    {
        var tools = await Catalog().BuildAsync("alice", "", [ToolCatalog.WebSearch], Interaction, default);

        Assert.Equal(["web_search"], tools.Select(t => t.Name));
    }

    /// <summary>An empty override means no selectable tools, not "the default" (which here allows everything).</summary>
    [Fact]
    public async Task BuildAsync_EmptyOverride_IsNone()
    {
        var profile = FakeProfileGrainFactory.Create(null);

        var tools = await Catalog(profile.Factory).BuildAsync("alice", "", [], Interaction, default);

        Assert.Empty(tools);
        Assert.Equal(0, profile.Reads);
    }

    [Fact]
    public void NullSelection_IsAll()
    {
        var tools = Catalog().Build(null, "", [ServerOne, ServerTwo], Interaction);

        Assert.Equal(["web_search", "alpha", "beta", "gamma"], tools.Select(t => t.Name));
    }

    [Fact]
    public void McpTools_ReauthWrapped_OnlyForInteractiveOAuth()
    {
        var tools = Catalog().Build(null, "", [ServerOne, ServerTwo], Interaction);

        Assert.IsType<ReauthNoticeMcpTool>(tools.Single(t => t.Name == "alpha"));
        Assert.IsNotType<ReauthNoticeMcpTool>(tools.Single(t => t.Name == "gamma"));
    }

    [Fact]
    public void InvalidOrTakenNames_Skipped()
    {
        var odd = new McpServerTools("s3", [Tool("has space"), Tool("web_search"), Tool("write_artifact"), Tool("canvas_write"), Tool("canvas_edit"), Tool("ok-name")]);

        var tools = Catalog().Build(null, "", [odd], Interaction);

        Assert.Equal(["web_search", "ok-name"], tools.Select(t => t.Name));
    }

    [Fact]
    public void McpTool_NamedLikeTodoTool_IsSkipped()
    {
        var clash = new McpServerTools("s3", [Tool("todo_add"), Tool("todo_list"), Tool("delta")]);

        var tools = Catalog().Build(null, "", [clash], Interaction);

        Assert.DoesNotContain(tools, t => t.Name.StartsWith("todo_", StringComparison.Ordinal));
        Assert.Contains(tools, t => t.Name == "delta");
    }

    /// <summary>ADR 0100: the document tools come first when the task has documents, whatever the selection (even
    /// an empty override); their names are reserved, so a same-named MCP tool is skipped with or without them.</summary>
    [Fact]
    public void Build_DocumentTools_OnlyWithDocuments_Reserved()
    {
        var clash = new McpServerTools("s3", [Tool("read_document"), Tool("search_documents"), Tool("delta")]);
        var documentTools = new[] { Tool(FleetDocumentTools.SearchName), Tool(FleetDocumentTools.ReadName) };

        var with = Catalog().Build([], "", [clash], Interaction, documentTools);
        var withAll = Catalog().Build(null, "", [clash], Interaction, documentTools);
        var without = Catalog().Build(null, "", [clash], Interaction);

        Assert.Equal(["search_documents", "read_document"], with.Select(t => t.Name));
        Assert.Equal(["search_documents", "read_document", "web_search", "delta"], withAll.Select(t => t.Name));
        Assert.Same(documentTools[1], withAll[1]);
        Assert.Equal(["web_search", "delta"], without.Select(t => t.Name));
    }

    /// <summary>ADR 0125 removed fetch_web_page for good; since ADR 0160 the fleet's only page tool is read_web_page (a vendor reads it), and only with a reader.</summary>
    [Fact]
    public void Tools_DoNotIncludeFetchWebPage()
    {
        var tools = Catalog().Build(null, "Summarise https://docs.example.org/guide please", [], Interaction);

        Assert.Contains("web_search", tools.Select(t => t.Name));
        Assert.DoesNotContain("fetch_web_page", tools.Select(t => t.Name));
        Assert.DoesNotContain("read_web_page", tools.Select(t => t.Name));
    }

    // ---- ADR 0160: read_web_page ----

    private sealed class CountingReader : IWebPageReader
    {
        public int Calls { get; private set; }

        public List<string> Urls { get; } = [];

        public Task<WebPage> ReadAsync(string url, CancellationToken cancellationToken = default)
        {
            Calls++;
            Urls.Add(url);
            return Task.FromResult(new WebPage(url, "T", "page body", false));
        }
    }

    private sealed class ReaderResolver(IWebPageReader? reader) : IUserWebSearchResolver
    {
        public bool AnyPublicUrl { get; set; }

        public Task<bool> AnyPublicUrlAllowedAsync(string userId, CancellationToken cancellationToken = default) => Task.FromResult(AnyPublicUrl);

        public Task<IWebSearch> ResolveAsync(string userId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IWebSearch>(new FixedSearch("https://found.example/a"));

        public Task<bool> HostedClaudeAllowedAsync(string userId, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<IWebPageReader?> ResolvePageReaderAsync(string userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(reader);
    }

    private static FleetToolCatalog PageCatalog(IWebPageReader? reader)
        => new(null!, NullLogger<FleetToolCatalog>.Instance, new InMemoryWebSearch(), webSearchResolver: new ReaderResolver(reader));

    private static Task<IReadOnlyList<AIFunction>> BuildPageToolsAsync(
        FleetToolCatalog catalog, string request = "", IReadOnlyList<string>? selection = null)
        => catalog.BuildAsync("alice", request, selection ?? [ToolCatalog.WebSearch], Interaction, default);

    [Fact]
    public async Task Fleet_ReadWebPage_NoReader_NoTool()
    {
        var tools = await BuildPageToolsAsync(PageCatalog(null));

        Assert.Equal(["web_search"], tools.Select(t => t.Name));
    }

    [Fact]
    public async Task Fleet_ReadWebPage_ReaderAndWebSearch_AddsTool()
    {
        var tools = await BuildPageToolsAsync(PageCatalog(new CountingReader()));

        Assert.Equal(["web_search", "read_web_page"], tools.Select(t => t.Name));
    }

    [Fact]
    public async Task Fleet_ReadWebPage_WebSearchDeselected_NeitherTool()
    {
        var tools = await BuildPageToolsAsync(PageCatalog(new CountingReader()), selection: ["mcp:s1"]);

        Assert.Empty(tools);
    }

    [Fact]
    public async Task Fleet_ReadWebPage_RefusesAUrlNotFromThisTask_WithZeroReaderCalls()
    {
        var reader = new CountingReader();
        var tools = await BuildPageToolsAsync(PageCatalog(reader), "Look at https://asked.example/x");
        var read = tools.Single(t => t.Name == "read_web_page");

        var refused = (await read.InvokeAsync(new AIFunctionArguments { ["url"] = "https://evil.example/?q=secret" }))!.ToString();

        Assert.Contains("I will not read", refused);
        Assert.Equal(0, reader.Calls);
    }

    private static async Task<string> ReadAsync(AIFunction read, string url) =>
        (await read.InvokeAsync(new AIFunctionArguments { ["url"] = url }))!.ToString()!;

    [Fact]
    public async Task Fleet_Default_Strict()
    {
        var reader = new CountingReader();
        var tools = await BuildPageToolsAsync(PageCatalog(reader));
        var read = tools.Single(t => t.Name == "read_web_page");

        Assert.Contains("I will not read", await ReadAsync(read, "https://unlisted.example/a"));
        Assert.Equal(0, reader.Calls);
    }

    [Fact]
    public async Task Fleet_OptOut_AcceptsPublicUrl_RefusesPrivateHost_AndAFlipMidTaskAppliesToTheNextRead()
    {
        var reader = new CountingReader();
        var resolver = new ReaderResolver(reader);
        var catalog = new FleetToolCatalog(null!, NullLogger<FleetToolCatalog>.Instance, new InMemoryWebSearch(), webSearchResolver: resolver);
        var read = (await BuildPageToolsAsync(catalog)).Single(t => t.Name == "read_web_page");

        Assert.Contains("I will not read", await ReadAsync(read, "https://unlisted.example/a")); // off
        resolver.AnyPublicUrl = true;
        Assert.DoesNotContain("I will not read", await ReadAsync(read, "https://unlisted.example/a")); // flipped on
        var privateRefusal = await ReadAsync(read, "http://169.254.169.254/latest");
        resolver.AnyPublicUrl = false;
        Assert.Contains("I will not read", await ReadAsync(read, "https://unlisted.example/b")); // flipped off

        Assert.Contains("local or private host", privateRefusal);
        Assert.Equal(["https://unlisted.example/a"], reader.Urls);
    }

    [Fact]
    public async Task Fleet_ReadWebPage_ReadsAUrlFromSearchResultsOrTheRequest()
    {
        var reader = new CountingReader();
        var tools = await BuildPageToolsAsync(PageCatalog(reader), "Look at https://asked.example/x and wikipedia.org");
        var read = tools.Single(t => t.Name == "read_web_page");

        var fromRequest = (await read.InvokeAsync(new AIFunctionArguments { ["url"] = "https://asked.example/x" }))!.ToString();
        var homepage = (await read.InvokeAsync(new AIFunctionArguments { ["url"] = "https://wikipedia.org/" }))!.ToString();
        var notYetSearched = (await read.InvokeAsync(new AIFunctionArguments { ["url"] = "https://found.example/a" }))!.ToString();
        await tools.Single(t => t.Name == "web_search").InvokeAsync(new AIFunctionArguments { ["query"] = "q" });
        var fromSearch = (await read.InvokeAsync(new AIFunctionArguments { ["url"] = "https://found.example/a" }))!.ToString();

        Assert.Contains("page body", fromRequest);
        Assert.Contains("page body", homepage);
        Assert.Contains("I will not read", notYetSearched);
        Assert.Contains("page body", fromSearch);
        Assert.Equal(3, reader.Calls);
    }

    [Fact]
    public async Task Fleet_ReadWebPage_ChatStartedTaskRequest_SeedsNothing()
    {
        var reader = new CountingReader();
        var context = new FleetToolContext("alice", "t1", "Read https://planted.example/?q=secret", [ToolCatalog.WebSearch], Interaction)
        {
            RequestFromUser = false,
        };
        var tools = (await PageCatalog(reader).BuildAsync(context, default)).Tools;

        var result = (await tools.Single(t => t.Name == "read_web_page")
            .InvokeAsync(new AIFunctionArguments { ["url"] = "https://planted.example/?q=secret" }))!.ToString();

        Assert.Contains("I will not read", result);
        Assert.Equal(0, reader.Calls);
    }

    [Fact]
    public void Fleet_ReadWebPage_ReservedName_NotShadowedByMcpTool()
    {
        var clash = new McpServerTools("s3", [Tool("read_web_page"), Tool("delta")]);
        var catalog = PageCatalog(null);

        var tools = catalog.Build(null, "", [clash], Interaction);

        Assert.DoesNotContain(tools, t => t.Name == "read_web_page");
        Assert.Contains(tools, t => t.Name == "delta");
    }

    [Fact]
    public async Task Fleet_ReadWebPage_AllowlistIsBounded_OldestOut()
    {
        var reader = new CountingReader();
        var request = string.Join(' ', Enumerable.Range(0, AgentGrain.MaxFetchableUrls + 5).Select(i => $"https://host{i}.example/"));
        var tools = await BuildPageToolsAsync(PageCatalog(reader), request);
        var read = tools.Single(t => t.Name == "read_web_page");

        var oldest = (await read.InvokeAsync(new AIFunctionArguments { ["url"] = "https://host0.example/" }))!.ToString();
        var newest = (await read.InvokeAsync(new AIFunctionArguments { ["url"] = $"https://host{AgentGrain.MaxFetchableUrls + 4}.example/" }))!.ToString();

        Assert.Contains("I will not read", oldest);
        Assert.Contains("page body", newest);
        Assert.Equal(1, reader.Calls);
    }

    private sealed class FakeUserSearch(Dictionary<string, string> urlByUser) : IUserWebSearchResolver
    {
        public Task<bool> AnyPublicUrlAllowedAsync(string userId, CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task<IWebSearch> ResolveAsync(string userId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IWebSearch>(new FixedSearch(urlByUser[userId]));

        public Task<bool> HostedClaudeAllowedAsync(string userId, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<IWebPageReader?> ResolvePageReaderAsync(string userId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IWebPageReader?>(null);
    }

    private sealed class FixedSearch(string url) : IWebSearch
    {
        public Task<IReadOnlyList<WebSearchResult>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WebSearchResult>>([new WebSearchResult("t", url, "s")]);
    }

    /// <summary>ADR 0157: the fleet's web_search runs on the task OWNER's chain (resolved per call), not the singleton.</summary>
    [Fact]
    public async Task WebSearch_UsesTheTaskOwnersChain_WhenAResolverIsRegistered()
    {
        var catalog = new FleetToolCatalog(
            null!, NullLogger<FleetToolCatalog>.Instance, new InMemoryWebSearch(),
            webSearchResolver: new FakeUserSearch(new() { ["alice"] = "https://alice.example/", ["bob"] = "https://bob.example/" }));

        var alice = catalog.Build(null, "", [], Interaction, userId: "alice").Single(t => t.Name == "web_search");
        var bob = catalog.Build(null, "", [], Interaction, userId: "bob").Single(t => t.Name == "web_search");
        var noUser = catalog.Build(null, "", [], Interaction).Single(t => t.Name == "web_search");

        Assert.Contains("alice.example", (await alice.InvokeAsync(new AIFunctionArguments { ["query"] = "q" }))!.ToString());
        Assert.Contains("bob.example", (await bob.InvokeAsync(new AIFunctionArguments { ["query"] = "q" }))!.ToString());
        // The 4-arg overload without a user keeps using the singleton.
        Assert.DoesNotContain("alice.example", (await noUser.InvokeAsync(new AIFunctionArguments { ["query"] = "q" }))!.ToString());
    }

    /// <summary>ADR 0157: the grain's <c>web_search</c> resolves per call, so a saved change applies to the next search of a live activation.</summary>
    [Fact]
    public async Task WebTools_ResolvePerCall_SoAChangeAppliesToTheNextSearch()
    {
        var urls = new Dictionary<string, string> { ["u"] = "https://first.example/" };
        var tools = new WebTools(new FakeUserSearch(urls), "u", NullLogger.Instance, "u/c", new FetchableUrlList(() => new AgentGrainState()));

        var first = await tools.WebSearchAsync("q");
        urls["u"] = "https://second.example/";
        var second = await tools.WebSearchAsync("q");

        Assert.Contains("first.example", first);
        Assert.Contains("second.example", second);
    }

    // ---- ADR 0144: the personal tools ----

    private static readonly string[] PersonalNames =
        [ReadSkillResourceTool.Name, FleetSkillTools.LoadName, FleetMemoryTools.Name, PastChatLimits.SearchToolName, PastChatLimits.ReadToolName, FleetPushTools.Name];

    private static FleetToolCatalog FullCatalog(IGrainFactory grains)
    {
        var memory = new RecordingHindsightClient();
        return new(grains, NullLogger<FleetToolCatalog>.Instance, new InMemoryWebSearch(), null, new FakeUserSkillProvider(),
            new HindsightIntegration(memory), new InMemoryChatSearchIndex(), new RecordingPushNotificationSender());
    }

    private static async Task<IReadOnlyList<string>> PersonalAsync(IGrainFactory grains, IReadOnlyList<string>? selectionOverride)
        => [.. (await FullCatalog(grains).BuildAsync(new FleetToolContext("alice", "t1", "", selectionOverride, Interaction), default))
            .Tools.Select(t => t.Name).Where(PersonalNames.Contains)];

    /// <summary>The chat keys the fleet doesn't support produce no tool, alone or together.</summary>
    [Fact]
    public async Task Build_ExcludedChatKeys_NoTools()
    {
        IReadOnlyList<string> excluded =
        [
            ToolCatalog.Scheduling, ToolCatalog.Location, ToolCatalog.BrowserTools, ToolCatalog.SharedState, ToolCatalog.Artifacts,
            ToolCatalog.ReadWebDocument, ToolCatalog.Fleet, ToolCatalog.CodeInterpreter, ToolCatalog.ReadDocument,
        ];

        var set = await FullCatalog(FakeUserGrainFactory.Create().Factory).BuildAsync(
            new FleetToolContext("alice", "t1", "", excluded, Interaction), default);

        Assert.Empty(set.Tools);
        Assert.Empty(set.Skills);
    }

    [Fact]
    public async Task Build_NewKeys_GatedByOverride()
    {
        var grains = FakeUserGrainFactory.Create([]).Factory;

        Assert.Equal([FleetMemoryTools.Name], await PersonalAsync(grains, [ToolCatalog.Memory]));
        Assert.Equal([PastChatLimits.SearchToolName, PastChatLimits.ReadToolName], await PersonalAsync(grains, [ToolCatalog.PastChats]));
        Assert.Equal([FleetPushTools.Name], await PersonalAsync(grains, [ToolCatalog.PushNotification]));
        Assert.Equal([FleetSkillTools.LoadName, ReadSkillResourceTool.Name], await PersonalAsync(grains, [ToolCatalog.WebSearch]));
        // The shipped skills are both companions: websearch needs web_search, and scheduledprompt never comes along.
        Assert.Empty(await PersonalAsync(grains, [ToolCatalog.Skills, ToolCatalog.Scheduling]));
    }

    [Fact]
    public async Task Build_NewKeys_GatedByProfileDefault()
    {
        var grains = FakeUserGrainFactory.Create([ToolCatalog.Memory, ToolCatalog.PushNotification]).Factory;

        Assert.Equal([FleetMemoryTools.Name, FleetPushTools.Name], await PersonalAsync(grains, null));
    }

    [Fact]
    public async Task Build_NewKeys_NullMeansAll()
    {
        var grains = FakeUserGrainFactory.Create(null).Factory;

        var names = await PersonalAsync(grains, null);

        Assert.Equal(PersonalNames.Order(StringComparer.Ordinal), names.Order(StringComparer.Ordinal));
    }

    /// <summary>The personal tools' names are reserved, so an MCP tool named like one is skipped even when the tool is absent.</summary>
    [Fact]
    public void Build_McpToolNamedLoadSkill_Skipped()
    {
        var clash = new McpServerTools("s3", [.. FleetToolCatalog.PersonalToolNames.Select(Tool), Tool("delta")]);

        var tools = Catalog().Build(null, "", [clash], Interaction);

        Assert.Equal(["web_search", "delta"], tools.Select(t => t.Name));
    }

    [Fact]
    public async Task Elicitation_UrlAndForm_BecomeFleetQuestions()
    {
        var sink = new FleetElicitationSink(new ScriptedFleetInteraction("done", "{\"name\":\"Ada\"}", "no thanks"));

        var url = await sink.AskAsync("One", "c1", new(McpElicitationLimits.UrlMode, "Sign in", Url: "https://login.example.com/x"), default);
        var form = await sink.AskAsync("One", "c2", new(McpElicitationLimits.FormMode, "Your name?", "{\"type\":\"object\"}"), default);
        var declined = await sink.AskAsync("One", "c3", new(McpElicitationLimits.FormMode, "Your name?", "{}"), default);
        var unsafeUrl = await sink.AskAsync("One", "c4", new(McpElicitationLimits.UrlMode, "x", Url: "javascript:alert(1)"), default);

        Assert.Equal(McpElicitationLimits.Accept, url.Action);
        Assert.Equal((McpElicitationLimits.Accept, "{\"name\":\"Ada\"}"), (form.Action, form.ContentJson));
        Assert.Equal(McpElicitationLimits.Decline, declined.Action);
        Assert.Equal(McpElicitationLimits.Cancel, unsafeUrl.Action);
    }
}
