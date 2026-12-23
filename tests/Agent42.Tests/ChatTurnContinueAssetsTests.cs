using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>
/// Guards the frontend half of Continue (ADR 0175, phase 2 step 9). The repo has no JS test runner, so these are source-text checks on
/// the served assets, like <see cref="BackgroundRunAssetsTests"/>; the endpoint itself is covered by <see cref="ChatTurnApiTests"/>.
/// </summary>
[Collection("StaticAssets")]
public sealed class ChatTurnContinueAssetsTests(StaticAssetsServerFixture fixture)
{
    [Fact]
    public async Task OpeningAnInterruptedConversation_OffersContinue_ForThatTurn()
    {
        var conversations = await fixture.Client.GetStringAsync("/js/conversations.js");

        Assert.Contains("turn?.status === \"interrupted\"", conversations, StringComparison.Ordinal);
        Assert.Contains("renderContinueNotice(", conversations, StringComparison.Ordinal);
        Assert.Contains("continueTurnId: turn.turnId", conversations, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Send_PostsToTheContinueRoute_AndClearsTheNoticeBeforeCountingBubbles()
    {
        var send = await fixture.Client.GetStringAsync("/js/send.js");

        Assert.Contains("/turns/${encodeURIComponent(replay.continueTurnId)}/continue", send, StringComparison.Ordinal);
        // The notice is a .msg element: left in place it would skew the bubble count the recovery path measures history against.
        Assert.True(
            send.IndexOf("clearContinueNotice();", StringComparison.Ordinal) < send.IndexOf("const priorTurns", StringComparison.Ordinal),
            "The notice must be removed before the prior-turn count is taken.");
    }

    [Fact]
    public async Task TheNotice_IsAMessageElement_SoClearThreadRemovesIt()
    {
        var thread = await fixture.Client.GetStringAsync("/js/thread.js");

        Assert.Contains("msg.classList.add(\"msg--continue\")", thread, StringComparison.Ordinal);
        Assert.Contains("export function clearContinueNotice()", thread, StringComparison.Ordinal);
    }
}