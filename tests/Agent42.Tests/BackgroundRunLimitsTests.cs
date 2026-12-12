using Agent42.Agents;
using Microsoft.Extensions.AI;

namespace Agent42.Tests;

/// <summary>
/// The tool-call cap of a single-agent background run (ADR 0165, AC10): it applies to background runs only, past it the
/// tools are removed and a visible notice is appended, and an ordinary run is untouched.
/// </summary>
public sealed class BackgroundRunLimitsTests
{
    private sealed class RecordingClient : IChatClient
    {
        public List<(int Messages, int Tools, ChatToolMode? Mode)> Calls { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls.Add((messages.Count(), options?.Tools?.Count ?? 0, options?.ToolMode));
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "answer")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls.Add((messages.Count(), options?.Tools?.Count ?? 0, options?.ToolMode));
            yield return new ChatResponseUpdate(ChatRole.Assistant, "answer");
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static ChatOptions OptionsWithOneTool()
        => new() { Tools = [AIFunctionFactory.Create(() => "x", "t")], ToolMode = ChatToolMode.Auto };

    [Fact]
    public async Task IterationCap_OnlyBackground_OrdinaryRunIsUntouched()
    {
        var inner = new RecordingClient();
        var client = new BackgroundRunChatClient(inner);
        var ordinary = TurnContext.ForChat(ephemeral: false, interactive: true, broker: null);

        await TurnContext.RunInAsync(ordinary, async () =>
        {
            for (var i = 0; i < 100; i++)
            {
                await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], OptionsWithOneTool());
            }
        });

        Assert.All(inner.Calls, c => Assert.Equal((1, 1, (ChatToolMode?)ChatToolMode.Auto), c));
        Assert.False(ordinary.IterationCapHit);
        Assert.Equal(0, ordinary.ModelCalls);
    }

    [Fact]
    public async Task IterationCap_Background_StripsToolsAndAppendsNoticePastTheCap()
    {
        var inner = new RecordingClient();
        var client = new BackgroundRunChatClient(inner);
        var run = TurnContext.ForChat(ephemeral: false, interactive: false, broker: null, backgroundRunMaxToolIterations: 2);
        var responses = new List<ChatResponse>();

        await TurnContext.RunInAsync(run, async () =>
        {
            for (var i = 0; i < 3; i++)
            {
                responses.Add(await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], OptionsWithOneTool()));
            }
        });

        Assert.Equal((1, 1, (ChatToolMode?)ChatToolMode.Auto), inner.Calls[0]);
        Assert.Equal((1, 1, (ChatToolMode?)ChatToolMode.Auto), inner.Calls[1]);
        Assert.Equal(2, inner.Calls[2].Messages); // the wrap-up instruction was added
        Assert.Equal(0, inner.Calls[2].Tools);
        Assert.Equal(ChatToolMode.None, inner.Calls[2].Mode);
        Assert.True(run.IterationCapHit);
        Assert.Contains("tool-call limit", responses[2].Text);
        Assert.DoesNotContain("tool-call limit", responses[0].Text);
    }

    [Fact]
    public async Task IterationCap_Background_StreamingPastTheCapAppendsNotice()
    {
        var inner = new RecordingClient();
        var client = new BackgroundRunChatClient(inner);
        var run = TurnContext.ForChat(ephemeral: false, interactive: false, broker: null, backgroundRunMaxToolIterations: 1);
        var text = "";

        await TurnContext.RunInAsync(run, async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], OptionsWithOneTool()))
            {
            }

            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], OptionsWithOneTool()))
            {
                text += update.Text;
            }
        });

        Assert.Equal(0, inner.Calls[1].Tools);
        Assert.Contains("tool-call limit", text);
    }

    [Fact]
    public async Task IterationCap_OutsideARun_PassesThrough()
    {
        var inner = new RecordingClient();
        var client = new BackgroundRunChatClient(inner);

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], OptionsWithOneTool());

        Assert.Equal((1, 1, (ChatToolMode?)ChatToolMode.Auto), inner.Calls[0]);
    }

    [Fact]
    public void BackgroundFlavours_AreNotInteractive_AndOnlyTheRunPublishesAStopHandle()
    {
        var run = TurnContext.ForChat(ephemeral: false, interactive: true, broker: null, backgroundRunMaxToolIterations: 5);
        var result = TurnContext.ForBackgroundResult();

        Assert.True(run.BackgroundRun);
        Assert.False(run.Interactive); // even if the caller asked for interactive: nobody can answer a client tool
        Assert.False(run.BackgroundResultTurn);
        Assert.True(result.BackgroundResultTurn);
        Assert.False(result.BackgroundRun);
        Assert.False(result.Interactive);
        Assert.False(TurnContext.Closed.BackgroundRun);
        Assert.Equal(0, TurnContext.Closed.RecordModelCall());
    }
}
