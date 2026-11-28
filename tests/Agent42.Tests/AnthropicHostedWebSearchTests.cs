using System.Net;
using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agent42.Tests;

/// <summary>
/// Claude's own web search in place of the web_search function, with fallback (ADR 0156). Driven through the real
/// provider composition on the stub transport, so what is asserted is the request body that goes on the wire.
///
/// <para>Each test uses its own API key, because the availability tracker is process-wide and keyed by key identity:
/// that keeps tests from benching each other without a global reset.</para>
/// </summary>
public sealed class AnthropicHostedWebSearchTests
{
    private const string NotEnabled =
        """{"type":"error","error":{"type":"invalid_request_error","message":"web search is not enabled for this organization"}}""";

    private static readonly AIFunction Shim = AIFunctionFactory.Create(() => "result", "web_search");
    private static readonly AIFunction Other = AIFunctionFactory.Create(() => "12:00", "get_time");

    private static HttpResponseMessage Rejected(string body = NotEnabled) =>
        new(HttpStatusCode.BadRequest) { Content = new StringContent(body) };

    private static ChatOptions Flagged() => new()
    {
        Tools = [Shim, Other],
        AdditionalProperties = new() { [HostedWebSearchFlag.PropertyName] = true, ["agent42.keep"] = "x" },
    };

    private static IChatClient Client(RecordingHttpHandler handler, string apiKey, bool hostedWebSearch = true)
    {
        var options = new ProviderOptions
        {
            Kind = ProviderKind.Anthropic,
            Endpoint = "https://anthropic.stub",
            ApiKey = apiKey,
            Models = [new ConfiguredModel { Id = "claude-test", SupportsTools = true }],
        };
        var provider = MultiProviderChatClientFactory.Provider.Anthropic(options, new Uri(options.Endpoint), apiKey, handler);
        return new MultiProviderChatClientFactory(
            new Dictionary<string, MultiProviderChatClientFactory.Provider> { ["claude"] = provider },
            "claude:claude-test", "test", NullLogger<MultiProviderChatClientFactory>.Instance,
            hostedWebSearch: hostedWebSearch).GetClient("claude:claude-test");
    }

    // The hosted switch is per run (ADR 0157): an interactive chat turn whose user allows it, unless a test says otherwise.
    private static Task<T> Interactive<T>(Func<Task<T>> body, bool userAllows = true)
    {
        var turn = TurnContext.ForChat(ephemeral: false, interactive: true, broker: null);
        turn.SetHostedWebSearchAllowed(userAllows);
        return TurnContext.RunInAsync(turn, async () => await body()).AsTask();
    }

    private static List<JsonElement> Tools(RecordingHttpHandler handler, int request) =>
        [.. AnthropicStub.Body(handler, request).GetProperty("tools").EnumerateArray()];

    private static bool HasHostedSearch(RecordingHttpHandler handler, int request) =>
        Tools(handler, request).Any(t => t.TryGetProperty("type", out var type) && type.GetString() == "web_search_20250305");

    private static bool HasShim(RecordingHttpHandler handler, int request) =>
        Tools(handler, request).Any(t => t.GetProperty("name").GetString() == "web_search"
            && !(t.TryGetProperty("type", out var type) && type.GetString() == "web_search_20250305"));

    private static async Task<string> RunAsync(IChatClient client, ChatOptions? options = null)
    {
        var response = await client.GetResponseAsync("search please", options ?? Flagged());
        return response.Text;
    }

    // AC22: flag + interactive turn + not benched: the function becomes the hosted tool, other tools are untouched, and
    // the flag never reaches the SDK (the request body has no trace of it).
    [Fact]
    public async Task FlaggedInteractiveTurn_SwapsTheFunctionForTheHostedTool()
    {
        var handler = AnthropicStub.Sequence(() => RecordingHttpHandler.Json(AnthropicStub.JsonText));

        await Interactive(() => RunAsync(Client(handler, "key-swap")));

        Assert.True(HasHostedSearch(handler, 0));
        Assert.False(HasShim(handler, 0));
        Assert.Contains(Tools(handler, 0), t => t.GetProperty("name").GetString() == "get_time");
        Assert.DoesNotContain(HostedWebSearchFlag.PropertyName, handler.Recorded[0].Body, StringComparison.Ordinal);
    }

    // AC23: without the flag (the fleet, any other caller) the tools are untouched.
    [Fact]
    public async Task WithoutTheFlag_TheFunctionStaysAFunction()
    {
        var handler = AnthropicStub.Sequence(() => RecordingHttpHandler.Json(AnthropicStub.JsonText));

        await Interactive(() => RunAsync(Client(handler, "key-noflag"), new ChatOptions { Tools = [Shim, Other] }));

        Assert.False(HasHostedSearch(handler, 0));
        Assert.True(HasShim(handler, 0));
    }

    // AC33: only an interactive turn swaps. A background turn (stored agent run, reminder, email) and a call outside any
    // run (the closed context, which the fleet gets) keep the function, so no unattended path spends the user's searches.
    [Fact]
    public async Task ANonInteractiveTurn_KeepsTheFunction()
    {
        var background = AnthropicStub.Sequence(() => RecordingHttpHandler.Json(AnthropicStub.JsonText));
        var outside = AnthropicStub.Sequence(() => RecordingHttpHandler.Json(AnthropicStub.JsonText));

        await TurnContext.RunInAsync(TurnContext.ForBackground(), async () => await RunAsync(Client(background, "key-bg")));
        await RunAsync(Client(outside, "key-outside"));

        foreach (var handler in new[] { background, outside })
        {
            Assert.False(HasHostedSearch(handler, 0));
            Assert.True(HasShim(handler, 0));
            Assert.DoesNotContain(HostedWebSearchFlag.PropertyName, handler.Recorded[0].Body, StringComparison.Ordinal);
        }
    }

    // ADR 0157: the user's own switch. Off keeps the function; on with the operator kill switch off keeps it too; the
    // closed context (no decision made) says no; and a change applies on the next turn of the same client.
    [Fact]
    public async Task TheUsersSwitch_DecidesPerRun_AndTheKillSwitchStillWins()
    {
        var off = AnthropicStub.Sequence(() => RecordingHttpHandler.Json(AnthropicStub.JsonText));
        var killed = AnthropicStub.Sequence(() => RecordingHttpHandler.Json(AnthropicStub.JsonText));
        var both = AnthropicStub.Sequence(() => RecordingHttpHandler.Json(AnthropicStub.JsonText));

        await Interactive(() => RunAsync(Client(off, "key-user-off")), userAllows: false);
        await Interactive(() => RunAsync(Client(killed, "key-user-on-killed", hostedWebSearch: false)));
        var client = Client(both, "key-user-flips");
        await Interactive(() => RunAsync(client), userAllows: false);
        await Interactive(() => RunAsync(client), userAllows: true);

        Assert.False(HasHostedSearch(off, 0));
        Assert.True(HasShim(off, 0));
        Assert.False(HasHostedSearch(killed, 0));
        Assert.True(HasShim(killed, 0));
        Assert.False(HasHostedSearch(both, 0));
        Assert.True(HasHostedSearch(both, 1));
    }

    [Fact]
    public void TheClosedContext_FailsClosedAndIgnoresTheSwitch()
    {
        TurnContext.Closed.SetHostedWebSearchAllowed(true);

        Assert.False(TurnContext.Closed.HostedWebSearchAllowed);
        Assert.False(TurnContext.ForBackground().HostedWebSearchAllowed);
    }

    // AC31: the kill switch turns the swap off.
    [Fact]
    public async Task TheKillSwitch_TurnsTheSwapOff()
    {
        var handler = AnthropicStub.Sequence(() => RecordingHttpHandler.Json(AnthropicStub.JsonText));

        await Interactive(() => RunAsync(Client(handler, "key-killed", hostedWebSearch: false)));

        Assert.False(HasHostedSearch(handler, 0));
        Assert.True(HasShim(handler, 0));
    }

    // AC24: a classified rejection retries ONCE with the function intact and benches hosted search, so the next call does
    // not even try the hosted tool.
    [Fact]
    public async Task ARejection_RetriesOnceWithTheFunction_AndBenches()
    {
        var handler = AnthropicStub.Sequence(() => Rejected(), () => RecordingHttpHandler.Json(AnthropicStub.JsonText));
        var client = Client(handler, "key-reject");

        var first = await Interactive(() => RunAsync(client));
        var second = await Interactive(() => RunAsync(client));

        Assert.Equal("It is noon.", first);
        Assert.Equal("It is noon.", second);
        Assert.Equal(3, handler.Recorded.Count);
        Assert.True(HasHostedSearch(handler, 0));
        Assert.True(HasShim(handler, 1) && !HasHostedSearch(handler, 1));
        Assert.True(HasShim(handler, 2) && !HasHostedSearch(handler, 2)); // benched: no hosted attempt at all
    }

    // AC25: an unclassified error is not retried; neither is a second rejection.
    [Fact]
    public async Task AnUnrelatedBadRequest_IsNotRetried()
    {
        var handler = AnthropicStub.Sequence(() => Rejected("""{"type":"error","error":{"type":"invalid_request_error","message":"max_tokens is too large"}}"""));

        await Assert.ThrowsAnyAsync<Exception>(() => Interactive(() => RunAsync(Client(handler, "key-unrelated"))));

        Assert.Single(handler.Recorded);
    }

    [Fact]
    public async Task ASecondRejection_IsNotRetried()
    {
        var handler = AnthropicStub.Sequence(() => Rejected()); // the retry is rejected too

        await Assert.ThrowsAnyAsync<Exception>(() => Interactive(() => RunAsync(Client(handler, "key-twice"))));

        Assert.Equal(2, handler.Recorded.Count);
    }

    [Fact]
    public async Task ACancellation_IsNotARejection()
    {
        var handler = AnthropicStub.Sequence(() => RecordingHttpHandler.Json(AnthropicStub.JsonText));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Interactive(() => Client(handler, "key-cancel").GetResponseAsync("hi", Flagged(), cts.Token)));

        Assert.True(handler.Recorded.Count <= 1);
        Assert.False(HostedWebSearchAvailability.IsBenched(
            HostedWebSearchAvailability.IdentityOf(ProviderKind.Anthropic, "https://anthropic.stub", "key-cancel"), TimeProvider.System));
    }

    // AC26: a streamed rejection is retried before any update is yielded, and no update is emitted twice.
    [Fact]
    public async Task AStreamedRejection_IsRetriedBeforeAnyUpdate_WithoutDuplicates()
    {
        var handler = AnthropicStub.Sequence(() => Rejected(), () => AnthropicStub.Sse(AnthropicStub.StreamedText));
        var client = Client(handler, "key-stream");

        var updates = await Interactive(async () =>
        {
            var seen = new List<ChatResponseUpdate>();
            await foreach (var update in client.GetStreamingResponseAsync("search please", Flagged()))
            {
                seen.Add(update);
            }

            return seen;
        });

        Assert.Equal(2, handler.Recorded.Count);
        Assert.True(HasHostedSearch(handler, 0));
        Assert.False(HasHostedSearch(handler, 1));
        var text = string.Concat(updates.Select(u => u.Text));
        Assert.Equal(1, text.Split("noon").Length - 1); // the answer exactly once
    }

    // AC32: one user's rejection (their Console setting is off) must not bench hosted search for another user.
    [Fact]
    public async Task OneUsersRejection_DoesNotBenchAnotherUser()
    {
        var rejecting = AnthropicStub.Sequence(() => Rejected(), () => RecordingHttpHandler.Json(AnthropicStub.JsonText));
        var healthy = AnthropicStub.Sequence(() => RecordingHttpHandler.Json(AnthropicStub.JsonText));

        await Interactive(() => RunAsync(Client(rejecting, "key-user-a")));
        await Interactive(() => RunAsync(Client(healthy, "key-user-b")));

        Assert.True(HasHostedSearch(healthy, 0));
    }

    // AC30: on a STREAMED response (the path the app always uses) the SDK maps the server-tool blocks without throwing, the
    // result URL arrives as a UriContent, the encrypted payloads are never surfaced, and the citation rides the answer text.
    [Fact]
    public async Task AStreamedHostedSearch_MapsWithoutThrowing_AndLeaksNoEncryptedPayload()
    {
        var handler = AnthropicStub.Sequence(() => AnthropicStub.Sse(AnthropicStub.StreamedHostedWebSearch));
        var client = Client(handler, "key-streamed-search");

        var contents = await Interactive(async () =>
        {
            var seen = new List<AIContent>();
            await foreach (var update in client.GetStreamingResponseAsync("search please", Flagged()))
            {
                seen.AddRange(update.Contents);
            }

            return seen;
        });

        Assert.Contains(contents, c => c is WebSearchToolCallContent { CallId: "srvtoolu_1" });
        var result = Assert.Single(contents.OfType<WebSearchToolResultContent>());
        Assert.Equal("https://learn.microsoft.com/orleans", Assert.Single(result.Outputs!.OfType<UriContent>()).Uri.ToString());
        Assert.Contains(contents.OfType<TextContent>(), t => t.Annotations?.OfType<CitationAnnotation>().Any() == true);
        var everything = JsonSerializer.Serialize(contents.Where(c => c is not UsageContent).Select(c => c.ToString()));
        Assert.DoesNotContain("ENC-SECRET-PAYLOAD", everything, StringComparison.Ordinal);
        var usage = contents.OfType<UsageContent>().Single().Details;
        Assert.Equal(1, usage.AdditionalCounts!["WebSearchRequests"]);
    }

    [Fact]
    public void TheIdentity_NeverContainsTheKey_AndDiffersPerKey()
    {
        var a = HostedWebSearchAvailability.IdentityOf(ProviderKind.Anthropic, "https://api.anthropic.com", "sk-ant-SECRET");
        var b = HostedWebSearchAvailability.IdentityOf(ProviderKind.Anthropic, "https://api.anthropic.com", "sk-ant-OTHER");

        Assert.DoesNotContain("SECRET", a);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void TheBench_ExpiresAfterTheCooldown()
    {
        var time = new ManualTime();
        const string identity = "test|expiry|abc";

        Assert.True(HostedWebSearchAvailability.Bench(identity, time));
        Assert.False(HostedWebSearchAvailability.Bench(identity, time)); // already benched: the caller logs once
        Assert.True(HostedWebSearchAvailability.IsBenched(identity, time));

        time.Advance(HostedWebSearchAvailability.Cooldown + TimeSpan.FromSeconds(1));

        Assert.False(HostedWebSearchAvailability.IsBenched(identity, time));
    }

    // AC24: the rejection is logged once, at Warning, with a fixed message (no key, no body).
    [Fact]
    public async Task TheRejection_IsLoggedOnce_AtWarning_WithoutTheKeyOrBody()
    {
        var logger = new CapturingLogger();
        var handler = AnthropicStub.Sequence(() => Rejected(), () => RecordingHttpHandler.Json(AnthropicStub.JsonText));
        var inner = Client(handler, "key-log-inner");
        var wrapper = new AnthropicHostedWebSearchChatClient(inner, "test|log|id", logger);

        await Interactive(() => RunAsync(wrapper));
        await Interactive(() => RunAsync(wrapper));

        var warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("Console", warning.Message);
        Assert.DoesNotContain("key-log", warning.Message);
        Assert.DoesNotContain("not enabled for this organization", warning.Message);
    }

    [Theory]
    [InlineData("""{"type":"error","error":{"type":"invalid_request_error","message":"The web_search tool is not supported by this model"}}""", true)]
    [InlineData("""{"type":"error","error":{"type":"invalid_request_error","message":"max_tokens is too large"}}""", false)]
    // Names the tool but is about malformed history, not availability: must not bench every conversation.
    [InlineData("""{"type":"error","error":{"type":"invalid_request_error","message":"web_search_tool_result must follow a server_tool_use block"}}""", false)]
    public async Task OnlyAMessageSayingWebSearchIsUnavailableIsARejection(string body, bool classified)
    {
        var handler = AnthropicStub.Sequence(() => Rejected(body), () => RecordingHttpHandler.Json(AnthropicStub.JsonText));

        var attempt = Interactive(() => RunAsync(Client(handler, "key-classify-" + classified)));

        if (classified)
        {
            Assert.Equal("It is noon.", await attempt);
        }
        else
        {
            await Assert.ThrowsAnyAsync<Exception>(() => attempt);
        }
    }

    // AC31: the WebSearch:AnthropicHosted switch. Only a value that parses as false turns it off: an unset deploy value is an
    // empty string, and a typo must not silently disable the feature.
    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("  ", true)]
    [InlineData("true", true)]
    [InlineData("nonsense", true)]
    [InlineData("false", false)]
    [InlineData("False", false)]
    public void TheKillSwitch_OnlyAFalseValueTurnsItOff(string? value, bool enabled)
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["WebSearch:AnthropicHosted"] = value })
            .Build();

        Assert.Equal(enabled, ModelProvidersRegistration.HostedWebSearchEnabled(config));
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }
}
