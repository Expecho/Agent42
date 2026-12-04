using Agent42.Agents;
using Microsoft.Extensions.AI;

namespace Agent42.Tests;

/// <summary>AC 5 (ADR 0162, D2): in a mail-watch turn only the allowlisted tools run; a refused one never calls through.</summary>
public class MailWatchAllowlistTests
{
    private sealed class Spy
    {
        public int Calls { get; private set; }

        public AIFunction Function { get; }

        public Spy(string name) => Function = AIFunctionFactory.Create(() => { Calls++; return "ran"; }, name);
    }

    private static (DraftOnlyTool Tool, Spy Spy) Wrap(string name, bool allowed)
    {
        var spy = new Spy(name);
        return (new DraftOnlyTool(spy.Function, allowed), spy);
    }

    private static async Task<object?> InvokeIn(TurnContext turn, AIFunction tool)
        => await TurnContext.RunInAsync(turn, async () => await tool.InvokeAsync(new AIFunctionArguments(), CancellationToken.None));

    [Theory]
    [InlineData("send_email")]
    [InlineData("send_draft")]
    [InlineData("trash_email")]
    [InlineData("schedule_prompt")]
    [InlineData("watch_email")]
    [InlineData("watch_email_thread")]
    [InlineData("start_fleet_task")]
    [InlineData("push")]
    [InlineData("retain_memory")]
    [InlineData("web_search")]
    [InlineData("fetch_url")]
    public async Task MailWatchAllowlist_RefusesAnythingNotAllowed_WithoutCallingThrough(string name)
    {
        var (tool, spy) = Wrap(name, allowed: false);

        var result = await InvokeIn(TurnContext.ForMailWatch(), tool);

        Assert.Equal(MailWatchLimits.DraftOnlyNotice, result);
        Assert.Equal(0, spy.Calls);
    }

    [Theory]
    [InlineData("read_email")]
    [InlineData("read_thread")]
    [InlineData("search_email")]
    [InlineData("list_labels")]
    [InlineData("draft_email")]
    [InlineData("get_date")]
    public async Task MailWatchAllowlist_AllowedToolsDelegate(string name)
    {
        var (tool, spy) = Wrap(name, allowed: true);

        var result = await InvokeIn(TurnContext.ForMailWatch(), tool);

        Assert.Equal("ran", result?.ToString());
        Assert.Equal(1, spy.Calls);
    }

    [Theory]
    [MemberData(nameof(NormalTurns))]
    public async Task MailWatchAllowlist_EveryToolDelegatesInANormalTurn(TurnContext turn)
    {
        var (tool, spy) = Wrap("send_email", allowed: false);

        var result = await InvokeIn(turn, tool);

        Assert.Equal("ran", result?.ToString());
        Assert.Equal(1, spy.Calls);
    }

    public static TheoryData<TurnContext> NormalTurns() => new()
    {
        TurnContext.ForChat(ephemeral: false, interactive: true, broker: null),
        TurnContext.ForBackground(),
        TurnContext.ForFleetResult(),
    };

    [Fact]
    public void MailWatchAllowlist_TheMailWatchTurnIsDraftOnlyAndNotUserAuthored()
    {
        var turn = TurnContext.ForMailWatch();

        Assert.True(turn.DraftOnly);
        Assert.False(turn.UserAuthored);
        Assert.False(turn.Ephemeral);
        Assert.False(TurnContext.ForBackground().DraftOnly);
        Assert.True(TurnContext.ForBackground().UserAuthored);
        Assert.False(TurnContext.Closed.UserAuthored);
    }

    [Fact]
    public void MailWatchAllowlist_ChatClientStripsHostedAndUnwrappedToolsAndTheHostedSearchFlag()
    {
        var allowed = new DraftOnlyTool(AIFunctionFactory.Create(() => "x", "draft_email"), allowed: true);
        var refused = new DraftOnlyTool(AIFunctionFactory.Create(() => "x", "send_email"), allowed: false);
        var provider = AIFunctionFactory.Create(() => "x", "load_skill"); // a context provider's tool, never wrapped
        var options = new ChatOptions
        {
            Tools = [allowed, refused, provider, new HostedWebSearchTool(), new HostedCodeInterpreterTool()],
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [HostedWebSearchFlag.PropertyName] = true,
                ["other"] = 1,
            },
        };

        var restricted = DraftOnlyChatClient.Restrict(options, TurnContext.ForMailWatch());

        Assert.NotNull(restricted);
        Assert.Same(allowed, Assert.Single(restricted.Tools!));
        Assert.False(restricted.AdditionalProperties!.ContainsKey(HostedWebSearchFlag.PropertyName));
        Assert.True(restricted.AdditionalProperties.ContainsKey("other"));
        // the caller's options are not edited
        Assert.Equal(5, options.Tools.Count);
        Assert.True(options.AdditionalProperties.ContainsKey(HostedWebSearchFlag.PropertyName));
    }

    [Fact]
    public void MailWatchAllowlist_ChatClientDropsACallToAToolThatWasNotOffered()
    {
        var options = new ChatOptions { Tools = [new DraftOnlyTool(AIFunctionFactory.Create(() => "x", "draft_email"), allowed: true)] };
        IList<AIContent> contents =
        [
            new TextContent("hi"),
            new FunctionCallContent("1", "load_skill"),
            new FunctionCallContent("2", "draft_email"),
            new FunctionCallContent("3", "send_email"),
        ];

        DraftOnlyChatClient.DropUnofferedCalls(contents, options);

        Assert.Equal(["hi", "draft_email"], contents.Select(c => c is FunctionCallContent f ? f.Name : ((TextContent)c).Text));
    }

    [Fact]
    public void MailWatchAllowlist_ChatClientPassesANormalRunThroughUntouched()
    {
        var options = new ChatOptions { Tools = [new HostedWebSearchTool()] };

        Assert.Same(options, DraftOnlyChatClient.Restrict(options, TurnContext.ForBackground()));
        Assert.Null(DraftOnlyChatClient.Restrict(null, TurnContext.ForMailWatch()));
    }
}
