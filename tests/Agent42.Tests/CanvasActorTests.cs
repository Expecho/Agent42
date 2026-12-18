using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agent42.Tests;

/// <summary>The label rules of a canvas sub-actor (ADR 0166 amendment): one normaliser, refusal over truncation.</summary>
public sealed class CanvasActorsTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData("reviewer", "reviewer")]
    [InlineData("  Test   Runner  ", "Test Runner")]
    [InlineData("agent-2_a.b", "agent-2_a.b")]
    public void Normalize_Accepts(string? raw, string expected)
    {
        Assert.Equal(expected, CanvasActors.Normalize(raw, out var refusal));
        Assert.Null(refusal);
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData("<b>x</b>")]
    [InlineData("tab\there")]
    [InlineData("line\nbreak")]
    [InlineData("emoji 🙂")]
    public void Normalize_RefusesOddCharacters(string raw)
    {
        Assert.Null(CanvasActors.Normalize(raw, out var refusal));
        Assert.Contains("letters, digits", refusal);
    }

    [Fact]
    public void Normalize_RefusesOverLength_AndNeverTruncates()
    {
        Assert.Equal(new string('a', CanvasActors.MaxChars), CanvasActors.Normalize(new string('a', CanvasActors.MaxChars), out var ok));
        Assert.Null(ok);
        Assert.Null(CanvasActors.Normalize(new string('a', CanvasActors.MaxChars + 1), out var refusal));
        Assert.Contains(CanvasActors.MaxChars.ToString(), refusal);
    }
}

/// <summary>
/// Sub-actors on the service (ADR 0166 amendment, ADR 0173 amendment): stamped at creation like the author name, never restamped by an
/// update, cleared by an owner restore, and never part of an access decision. Real grains and the real service.
/// </summary>
public sealed class CanvasActorServiceTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private static readonly CanvasAuthor Owner = new("owner", "Owner", CanvasAuthorKind.Owner);

    private sealed record Harness(string User, CanvasService Service, IGrainFactory Factory)
    {
        public async Task<string> NewCanvasAsync() => (await Service.CreateCanvasAsync(User, Owner, "Board")).Data!.Id;

        public async Task<CanvasAuthor> NewAgentAsync(string name)
        {
            var saved = await Factory.GetGrain<ICanvasAgentRegistryGrain>(User).MintAsync(new CanvasAgentSpec { Name = name, AllCanvases = true });
            return new CanvasAuthor(saved.Agent!.Id, name, CanvasAuthorKind.Agent);
        }

        public async Task<CanvasWidgetRecord> WidgetAsync(string canvas, string widget)
            => (await Factory.GetGrain<ICanvasGrain>(CanvasKeys.GrainKey(User, canvas)).GetAsync()).Widgets.Single(w => w.Id == widget);
    }

    private Harness NewHarness(IOfficeActivity? office = null)
        => new("cas-" + Guid.NewGuid().ToString("N"),
            new CanvasService(new CanvasGrains(Cluster.GrainFactory), new InMemoryCanvasBlobs(), new CanvasEventHub(), new CanvasWriteLimiter(), NullLogger<CanvasService>.Instance, office: office),
            Cluster.GrainFactory);

    private const string Choice = """{"prompt":"Ship it?","type":"choice","choices":[{"id":"yes","label":"Yes"},{"id":"no","label":"No"}],"expiresInMinutes":60}""";

    [Fact]
    public async Task ActorWrite_ReportsTheActorsAvatarUnderItsParent_WithTheKindAsLabel_AndNoContent()
    {
        var office = new RecordingOffice();
        var h = NewHarness(office);
        var canvas = await h.NewCanvasAsync();
        var agent = await h.NewAgentAsync("Claude");

        var added = await h.Service.AddWidgetAsync(h.User, agent with { Actor = "Reviewer" }, canvas, "markdown", "SECRET-TITLE", "SECRET content");
        Assert.True(added.Ok, added.Message);

        var (user, signal) = Assert.Single(office.Reports);
        Assert.Equal(h.User, user);
        Assert.Equal(OfficeIds.CanvasActor(agent.Id, "reviewer"), signal.AvatarId);
        Assert.Equal(OfficeAvatarKinds.CanvasActor, signal.AvatarKind);
        Assert.Equal(OfficeIds.CanvasAgent(agent.Id), signal.Parent);
        Assert.Equal("Claude / Reviewer", signal.Name);
        Assert.Equal((OfficeStates.Working, OfficeStations.Whiteboard, "markdown"), (signal.State, signal.Station, signal.Label));
        Assert.DoesNotContain("SECRET", System.Text.Json.JsonSerializer.Serialize(signal));
    }

    [Fact]
    public async Task NoActor_ReportsTheKeysOwnAvatar_AsBefore()
    {
        var office = new RecordingOffice();
        var h = NewHarness(office);
        var canvas = await h.NewCanvasAsync();
        var agent = await h.NewAgentAsync("Claude");

        await h.Service.AddWidgetAsync(h.User, agent, canvas, "markdown", "t", "x");

        var signal = Assert.Single(office.Signals);
        Assert.Equal((OfficeIds.CanvasAgent(agent.Id), OfficeAvatarKinds.Canvas, (string?)null), (signal.AvatarId, signal.AvatarKind, signal.Parent));
    }

    [Fact]
    public async Task AnUpdate_LightsTheWriterActorsAvatar_NotTheCreators()
    {
        var office = new RecordingOffice();
        var h = NewHarness(office);
        var canvas = await h.NewCanvasAsync();
        var agent = await h.NewAgentAsync("Claude");
        var widget = (await h.Service.AddWidgetAsync(h.User, agent with { Actor = "planner" }, canvas, "markdown", "t", "x")).Data!.Widget!.Id;

        await h.Service.UpdateWidgetAsync(h.User, agent with { Actor = "coder" }, canvas, widget, null, "y");
        await h.Service.AppendWidgetAsync(h.User, agent with { Actor = "tester" }, canvas, (await h.Service.AddWidgetAsync(h.User, agent, canvas, "log", "l", "a")).Data!.Widget!.Id, "b");

        Assert.Equal(
            [OfficeIds.CanvasActor(agent.Id, "planner"), OfficeIds.CanvasActor(agent.Id, "coder"), OfficeIds.CanvasAgent(agent.Id), OfficeIds.CanvasActor(agent.Id, "tester")],
            office.Signals.Select(s => s.AvatarId));
    }

    [Fact]
    public async Task Question_WaitsAndReturnsOnTheCreatorsAvatar_EvenWhenAnotherActorRewordsIt()
    {
        var office = new RecordingOffice();
        var h = NewHarness(office);
        var canvas = await h.NewCanvasAsync();
        var agent = await h.NewAgentAsync("Claude");
        var asked = (await h.Service.AddWidgetAsync(h.User, agent with { Actor = "planner" }, canvas, "question", "Ship?", Choice)).Data!.Widget!;
        var planner = OfficeIds.CanvasActor(agent.Id, "planner");
        Assert.Equal((planner, OfficeStates.Waiting), (office.Signals[^1].AvatarId, office.Signals[^1].State));

        // Another actor of the same key rewrites the question: the asker is still the planner.
        var reworded = await h.Service.UpdateWidgetAsync(h.User, agent with { Actor = "coder" }, canvas, asked.Id, "Ship it now?", null);
        Assert.True(reworded.Ok, reworded.Message);
        Assert.Equal((planner, OfficeStates.Waiting), (office.Signals[^1].AvatarId, office.Signals[^1].State));

        var rev = reworded.Data!.Widget!.Rev;
        using var answer = System.Text.Json.JsonDocument.Parse("\"yes\"");
        var answered = await h.Service.AnswerQuestionAsync(h.User, Owner, canvas, asked.Id, rev, answer.RootElement.Clone(), declined: false);
        Assert.True(answered.Ok, answered.Message);

        Assert.Equal((planner, OfficeStates.Idle), (office.Signals[^1].AvatarId, office.Signals[^1].State));
    }

    [Fact]
    public async Task TheAnswer_IsReadableByAnyActorOfTheAskingKey_AndByNoOtherKey()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var asker = await h.NewAgentAsync("Claude");
        var stranger = await h.NewAgentAsync("Other");
        var question = (await h.Service.AddWidgetAsync(h.User, asker with { Actor = "planner" }, canvas, "question", "Ship?", Choice)).Data!.Widget!;

        var sameKeyOtherActor = await h.Service.GetAnswerAsync(h.User, asker with { Actor = "coder" }, canvas, question.Id);
        var otherKeySameActor = await h.Service.GetAnswerAsync(h.User, stranger with { Actor = "planner" }, canvas, question.Id);

        Assert.True(sameKeyOtherActor.Ok, sameKeyOtherActor.Message);
        Assert.False(otherKeySameActor.Ok);
    }

    [Fact]
    public async Task OverTheCap_TheWriteStillSucceeds_AndTheLabelIsStored()
    {
        var hub = new OfficePresenceHub(new OfficeHubOptions(MaxActorsPerAgent: 1));
        var h = NewHarness(hub);
        var canvas = await h.NewCanvasAsync();
        var agent = await h.NewAgentAsync("Claude");

        var first = await h.Service.AddWidgetAsync(h.User, agent with { Actor = "a" }, canvas, "markdown", "t", "x");
        var second = await h.Service.AddWidgetAsync(h.User, agent with { Actor = "b" }, canvas, "markdown", "t", "x");

        Assert.True(first.Ok && second.Ok);
        Assert.Equal("b", (await h.WidgetAsync(canvas, second.Data!.Widget!.Id)).Actor);
        var avatars = hub.Snapshot(h.User).Avatars.Select(a => a.AvatarId).ToList();
        Assert.Contains(OfficeIds.CanvasActor(agent.Id, "a"), avatars);
        Assert.DoesNotContain(OfficeIds.CanvasActor(agent.Id, "b"), avatars);
    }

    [Fact]
    public async Task AddWidget_StampsTheActor_AndNoActorLeavesItEmpty()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var agent = await h.NewAgentAsync("Claude");

        var withActor = await h.Service.AddWidgetAsync(h.User, agent with { Actor = "reviewer" }, canvas, "markdown", "a", "x");
        var without = await h.Service.AddWidgetAsync(h.User, agent, canvas, "markdown", "b", "x");

        Assert.Equal("reviewer", (await h.WidgetAsync(canvas, withActor.Data!.Widget!.Id)).Actor);
        Assert.Equal("", (await h.WidgetAsync(canvas, without.Data!.Widget!.Id)).Actor);
    }

    [Fact]
    public async Task UpdateByAnotherActor_DoesNotRestampTheStoredActor_AndTheKeysAgentStaysTheOwner()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var agent = await h.NewAgentAsync("Claude");
        var widget = (await h.Service.AddWidgetAsync(h.User, agent with { Actor = "planner" }, canvas, "markdown", "a", "x")).Data!.Widget!.Id;

        // Any actor of the same key may change the widget (the actor is a label, not a principal) ...
        var updated = await h.Service.UpdateWidgetAsync(h.User, agent with { Actor = "coder" }, canvas, widget, null, "y");

        Assert.True(updated.Ok, updated.Message);
        var stored = await h.WidgetAsync(canvas, widget);
        Assert.Equal("planner", stored.Actor);
        Assert.Equal(agent.Id, stored.AuthorId);
    }

    [Fact]
    public async Task AnotherKey_CannotTouchTheWidget_EvenWithTheSameActorLabel()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var first = await h.NewAgentAsync("One");
        var second = await h.NewAgentAsync("Two");
        var widget = (await h.Service.AddWidgetAsync(h.User, first with { Actor = "coder" }, canvas, "markdown", "a", "x")).Data!.Widget!.Id;

        var refused = await h.Service.UpdateWidgetAsync(h.User, second with { Actor = "coder" }, canvas, widget, null, "y");

        Assert.Equal(CanvasOutcome.Forbidden, refused.Status);
    }

    [Fact]
    public async Task ActorsOfOneKey_ShareThatKeysWriteLimit()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var agent = await h.NewAgentAsync("Claude");
        var refusals = 0;

        // The limiter keys on the author id, so cycling labels buys no extra writes. 100 is well past the per-minute limit.
        for (var i = 0; i < 100; i++)
        {
            var r = await h.Service.AddWidgetAsync(h.User, agent with { Actor = "a" + (i % 8) }, canvas, "text", "t", "x", new CanvasPlacement { X = i % 12, Y = i / 12 * 2 });
            refusals += r.Status == CanvasOutcome.RateLimited ? 1 : 0;
        }

        Assert.True(refusals > 0, "labels must not multiply the key's write budget");
    }
}
