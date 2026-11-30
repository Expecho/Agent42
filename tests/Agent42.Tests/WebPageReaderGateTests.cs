using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.AI;

namespace Agent42.Tests;

/// <summary>
/// ADR 0160: <see cref="WebPageReaderGateChatClient"/> hides <c>read_web_page</c> per request, from the run's
/// <see cref="TurnContext.WebPageReaderAvailable"/>, and only for a call that carries <see cref="WebPageReaderFlag"/>.
/// </summary>
public sealed class WebPageReaderGateTests
{
    private sealed class CapturingClient : IChatClient
    {
        public ChatOptions? Seen { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Seen = options;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Seen = options;
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static ChatOptions FlaggedOptions() => new()
    {
        Tools = [Tool("web_search"), Tool("read_web_page"), Tool("get_date")],
        AdditionalProperties = new AdditionalPropertiesDictionary
        {
            [WebPageReaderFlag.PropertyName] = true,
            ["other"] = "kept",
        },
    };

    private static AIFunction Tool(string name) => AIFunctionFactory.Create(() => "x", name);

    private static string[] Names(ChatOptions? options) => [.. options!.Tools!.Select(t => t.Name)];

    private static async Task<ChatOptions?> RunAsync(ChatOptions options, TurnContext turn, bool streaming = false)
    {
        var inner = new CapturingClient();
        var client = new WebPageReaderGateChatClient(inner);
        await TurnContext.RunInAsync(turn, async () =>
        {
            if (streaming)
            {
                await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], options))
                {
                }
            }
            else
            {
                await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options);
            }
        });
        return inner.Seen;
    }

    private static TurnContext Turn(bool available)
    {
        var turn = TurnContext.ForBackground();
        turn.SetWebPageReaderAvailable(available);
        return turn;
    }

    [Fact]
    public async Task Gate_RemovesTool_WhenUnavailable()
    {
        var options = FlaggedOptions();

        var seen = await RunAsync(options, Turn(available: false));

        Assert.Equal(["web_search", "get_date"], Names(seen));
        // The grain's shared options object is never mutated.
        Assert.Equal(["web_search", "read_web_page", "get_date"], Names(options));
        Assert.True(options.AdditionalProperties!.ContainsKey(WebPageReaderFlag.PropertyName));
    }

    [Fact]
    public async Task Gate_RemovesTool_WhenUnavailable_Streaming()
    {
        var seen = await RunAsync(FlaggedOptions(), Turn(available: false), streaming: true);

        Assert.Equal(["web_search", "get_date"], Names(seen));
    }

    [Fact]
    public async Task Gate_KeepsTool_WhenAvailable()
    {
        var seen = await RunAsync(FlaggedOptions(), Turn(available: true));

        Assert.Equal(["web_search", "read_web_page", "get_date"], Names(seen));
    }

    [Fact]
    public async Task Gate_AlwaysStripsTheFlag_KeepsOtherProperties()
    {
        foreach (var available in new[] { true, false })
        {
            var seen = await RunAsync(FlaggedOptions(), Turn(available));

            Assert.False(seen!.AdditionalProperties!.ContainsKey(WebPageReaderFlag.PropertyName));
            Assert.Equal("kept", seen.AdditionalProperties["other"]);
        }

        var onlyFlag = new ChatOptions
        {
            Tools = [Tool("read_web_page")],
            AdditionalProperties = new AdditionalPropertiesDictionary { [WebPageReaderFlag.PropertyName] = true },
        };
        Assert.Null((await RunAsync(onlyFlag, Turn(available: true)))!.AdditionalProperties);
    }

    [Fact]
    public async Task Gate_LeavesUnflaggedCallsAlone()
    {
        var options = new ChatOptions { Tools = [Tool("web_search"), Tool("read_web_page")] };

        var seen = await RunAsync(options, Turn(available: false));

        Assert.Same(options, seen);
        Assert.Equal(["web_search", "read_web_page"], Names(seen));
    }

    [Fact]
    public async Task Gate_NullOptions_PassThrough()
    {
        var inner = new CapturingClient();
        await new WebPageReaderGateChatClient(inner).GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], null);

        Assert.Null(inner.Seen);
    }

    [Fact]
    public async Task ClosedContext_HidesTool()
    {
        // No run in progress: CurrentOrClosed is the closed context, which says no (fail closed).
        var inner = new CapturingClient();
        await new WebPageReaderGateChatClient(inner).GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], FlaggedOptions());

        Assert.Equal(["web_search", "get_date"], Names(inner.Seen));
        Assert.False(TurnContext.Closed.WebPageReaderAvailable);

        var closed = TurnContext.Closed;
        closed.SetWebPageReaderAvailable(true);
        Assert.False(closed.WebPageReaderAvailable);
    }
}
