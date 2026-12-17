using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agent42.Tests;

/// <summary>
/// The Backend adapter behind <see cref="ICanvasWriter"/> (plan canvas-chat-push S1) over the REAL <see cref="CanvasService"/>
/// on real grains: limits, validation and the write limiter stay the service's, and the one rule the adapter adds is "a chat
/// changes only widgets it pushed". The last test drives the chat tools themselves over the real adapter (AC1 end to end).
/// </summary>
public sealed class CanvasWriterAdapterTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private static readonly CanvasAuthor Owner = new("owner", "Owner", CanvasAuthorKind.Owner);
    private static readonly CanvasAuthor ChatA = CanvasToolLimits.ChatAuthor("a", "Ada");
    private static readonly CanvasAuthor ChatB = CanvasToolLimits.ChatAuthor("b", "Bo");

    private sealed class Harness
    {
        public required string User { get; init; }
        public required CanvasService Service { get; init; }
        public required CanvasWriterAdapter Writer { get; init; }
        public required string CanvasId { get; init; }
    }

    private async Task<Harness> NewHarnessAsync()
    {
        var user = "cw-" + Guid.NewGuid().ToString("N");
        var service = new CanvasService(
            new CanvasGrains(Cluster.GrainFactory), new InMemoryCanvasBlobs(), new CanvasEventHub(), new CanvasWriteLimiter(),
            NullLogger<CanvasService>.Instance);
        var canvas = await service.CreateCanvasAsync(user, Owner, "Board");
        return new Harness { User = user, Service = service, Writer = new CanvasWriterAdapter(service), CanvasId = canvas.Data!.Id };
    }

    private static async Task<CanvasWidgetRecord> WidgetAsync(Harness h, string widgetId)
        => (await h.Service.GetCanvasAsync(h.User, Owner, h.CanvasId)).Data!.Widgets.Single(w => w.Id == widgetId);

    private static async Task<string> ContentAsync(Harness h, string widgetId)
        => (await h.Service.ReadWidgetContentAsync(h.User, Owner, h.CanvasId, widgetId)).Data!.Content;

    [Fact]
    public async Task List_ReturnsTheOwnersCanvases()
    {
        var h = await NewHarnessAsync();

        var listed = await h.Writer.ListAsync(h.User, ChatA);

        Assert.True(listed.Ok);
        Assert.Equal([new CanvasSummary(h.CanvasId, "Board")], listed.Canvases);
    }

    [Fact]
    public async Task Push_StoresAWidgetAttributedToTheChat()
    {
        var h = await NewHarnessAsync();

        var pushed = await h.Writer.PushAsync(h.User, ChatA, h.CanvasId, "markdown", "Report", "# Hi");

        Assert.True(pushed.Ok, pushed.Message);
        Assert.Equal(1, pushed.WidgetRev);
        var widget = await WidgetAsync(h, pushed.WidgetId!);
        Assert.Equal(("chat:a", "Ada", "Chat", "markdown"), (widget.AuthorId, widget.AuthorName, widget.AuthorKind, widget.Kind));
        Assert.Equal("# Hi", await ContentAsync(h, pushed.WidgetId!));
    }

    // Widget expiry: a chat sets, changes and clears the lifetime of its OWN widgets only; the default is never.
    [Fact]
    public async Task ExpireAfterHours_IsSetOnPush_ChangedByUpdate_AndOnlyOnOwnWidgets()
    {
        var h = await NewHarnessAsync();
        var plain = (await h.Writer.PushAsync(h.User, ChatA, h.CanvasId, "text", "Plain", "x")).WidgetId!;
        var timed = (await h.Writer.PushAsync(h.User, ChatA, h.CanvasId, "text", "Timed", "x", expireAfterHours: 4)).WidgetId!;
        var owners = (await h.Service.AddWidgetAsync(h.User, Owner, h.CanvasId, "text", "Owner's", "owner text")).Data!.Widget!.Id;

        Assert.Equal((0, default(DateTimeOffset)), ((await WidgetAsync(h, plain)).ExpireAfterHours, (await WidgetAsync(h, plain)).RemoveAfterUtc));
        Assert.Equal(4, (await WidgetAsync(h, timed)).ExpireAfterHours);
        Assert.True((await WidgetAsync(h, timed)).RemoveAfterUtc > default(DateTimeOffset));

        var lifetimeOnly = await h.Writer.UpdateAsync(h.User, ChatA, h.CanvasId, plain, null, null, expireAfterHours: 12);
        var withContent = await h.Writer.UpdateAsync(h.User, ChatA, h.CanvasId, timed, null, "fresh", expireAfterHours: 0);
        var byB = await h.Writer.UpdateAsync(h.User, ChatB, h.CanvasId, timed, null, null, expireAfterHours: 99);
        var ofOwner = await h.Writer.UpdateAsync(h.User, ChatA, h.CanvasId, owners, null, null, expireAfterHours: 1);
        var empty = await h.Writer.UpdateAsync(h.User, ChatA, h.CanvasId, plain, null, null);
        var bad = await h.Writer.PushAsync(h.User, ChatA, h.CanvasId, "text", "Bad", "x", expireAfterHours: 99999);

        Assert.True(lifetimeOnly.Ok, lifetimeOnly.Message);
        Assert.Equal(plain, lifetimeOnly.WidgetId);
        Assert.Equal(12, (await WidgetAsync(h, plain)).ExpireAfterHours);
        Assert.True(withContent.Ok, withContent.Message);
        Assert.Equal((0, default(DateTimeOffset)), ((await WidgetAsync(h, timed)).ExpireAfterHours, (await WidgetAsync(h, timed)).RemoveAfterUtc));
        Assert.False(byB.Ok);
        Assert.False(ofOwner.Ok);
        Assert.Equal(0, (await WidgetAsync(h, owners)).ExpireAfterHours);
        Assert.False(empty.Ok);
        Assert.False(bad.Ok);
    }

    // Tags (ADR 0166 amendment): a chat tags its OWN widgets only, in the same call as content and lifetime; an owner-set tag list is kept and
    // reported as a note while the content and the lifetime still land.
    [Fact]
    public async Task Tags_OwnWidgetsOnly_CombinedUpdate_AndOwnerWinsAsANote()
    {
        var h = await NewHarnessAsync();
        var mine = (await h.Writer.PushAsync(h.User, ChatA, h.CanvasId, "text", "Mine", "x", tags: ["Ops", "ci"])).WidgetId!;
        var owners = (await h.Service.AddWidgetAsync(h.User, Owner, h.CanvasId, "text", "Owner's", "owner text")).Data!.Widget!.Id;
        Assert.Equal(["ops", "ci"], (await WidgetAsync(h, mine)).Tags);

        var byB = await h.Writer.UpdateAsync(h.User, ChatB, h.CanvasId, mine, null, null, tags: ["b"]);
        var ofOwner = await h.Writer.UpdateAsync(h.User, ChatA, h.CanvasId, owners, null, null, tags: ["a"]);
        var combined = await h.Writer.UpdateAsync(h.User, ChatA, h.CanvasId, mine, null, "fresh", expireAfterHours: 2, tags: ["docs"]);
        var invalid = await h.Writer.UpdateAsync(h.User, ChatA, h.CanvasId, mine, null, null, tags: ["<b>"]);

        Assert.False(byB.Ok);
        Assert.False(ofOwner.Ok);
        Assert.Empty((await WidgetAsync(h, owners)).Tags);
        Assert.True(combined.Ok, combined.Message);
        Assert.Null(combined.Note);
        Assert.Equal(["docs"], (await WidgetAsync(h, mine)).Tags);
        Assert.Equal(2, (await WidgetAsync(h, mine)).ExpireAfterHours);
        Assert.False(invalid.Ok);

        await h.Service.SetWidgetTagsAsync(h.User, Owner, h.CanvasId, mine, ["mine"]);
        var locked = await h.Writer.UpdateAsync(h.User, ChatA, h.CanvasId, mine, null, "again", expireAfterHours: 5, tags: ["agent"]);
        var lockedAlone = await h.Writer.UpdateAsync(h.User, ChatA, h.CanvasId, mine, null, null, tags: ["agent"]);

        Assert.True(locked.Ok, locked.Message);
        Assert.Equal("Tags not changed: the owner set them.", locked.Note);
        Assert.Equal(["mine"], (await WidgetAsync(h, mine)).Tags);
        Assert.Equal(5, (await WidgetAsync(h, mine)).ExpireAfterHours);
        Assert.Equal("again", await ContentAsync(h, mine));
        Assert.False(lockedAlone.Ok);
        Assert.Contains("owner set", lockedAlone.Message);
    }

    // AC1: B cannot change A's widget, nor an owner's or a stored agent's; A can change its own. Nothing is written on a refusal.
    [Fact]
    public async Task Update_ChangesOnlyTheChatsOwnWidgets()
    {
        var h = await NewHarnessAsync();
        var mine = (await h.Writer.PushAsync(h.User, ChatA, h.CanvasId, "text", "Mine", "original")).WidgetId!;
        var owners = (await h.Service.AddWidgetAsync(h.User, Owner, h.CanvasId, "text", "Owner's", "owner text")).Data!.Widget!.Id;
        var minted = await Cluster.GrainFactory.GetGrain<ICanvasAgentRegistryGrain>(h.User)
            .MintAsync(new CanvasAgentSpec { Name = "Reporter", AllCanvases = true });
        var agent = new CanvasAuthor(minted.Agent!.Id, "Reporter", CanvasAuthorKind.Agent);
        var agents = (await h.Service.AddWidgetAsync(h.User, agent, h.CanvasId, "text", "Agent's", "agent text")).Data!.Widget!.Id;

        var byB = await h.Writer.UpdateAsync(h.User, ChatB, h.CanvasId, mine, null, "hijacked");
        var ofOwner = await h.Writer.UpdateAsync(h.User, ChatA, h.CanvasId, owners, null, "hijacked");
        var ofAgent = await h.Writer.UpdateAsync(h.User, ChatA, h.CanvasId, agents, null, "hijacked");
        var byA = await h.Writer.UpdateAsync(h.User, ChatA, h.CanvasId, mine, null, "revised");

        Assert.All(new[] { byB, ofOwner, ofAgent }, r =>
        {
            Assert.False(r.Ok);
            Assert.Contains("someone else", r.Message, StringComparison.Ordinal);
        });
        Assert.True(byA.Ok, byA.Message);
        Assert.Equal(2, byA.WidgetRev);
        Assert.Equal("revised", await ContentAsync(h, mine));
        Assert.Equal("owner text", await ContentAsync(h, owners));
        Assert.Equal("agent text", await ContentAsync(h, agents));
        Assert.Equal(1, (await WidgetAsync(h, owners)).Rev);
    }

    [Fact]
    public async Task Append_AddsToTheChatsOwnLog_AndRefusesSomeoneElsesAndANonLog()
    {
        var h = await NewHarnessAsync();
        var mine = (await h.Writer.PushAsync(h.User, ChatA, h.CanvasId, "log", "Mine", "start")).WidgetId!;
        var text = (await h.Writer.PushAsync(h.User, ChatA, h.CanvasId, "text", "Note", "note")).WidgetId!;
        var owners = (await h.Service.AddWidgetAsync(h.User, Owner, h.CanvasId, "log", "Owner log", "owner line")).Data!.Widget!.Id;

        var byB = await h.Writer.AppendAsync(h.User, ChatB, h.CanvasId, mine, "hijack");
        var ofOwner = await h.Writer.AppendAsync(h.User, ChatA, h.CanvasId, owners, "hijack");
        var nonLog = await h.Writer.AppendAsync(h.User, ChatA, h.CanvasId, text, "x");
        var byA = await h.Writer.AppendAsync(h.User, ChatA, h.CanvasId, mine, "next");

        Assert.Contains("someone else", byB.Message, StringComparison.Ordinal);
        Assert.Contains("someone else", ofOwner.Message, StringComparison.Ordinal);
        Assert.False(nonLog.Ok);
        Assert.Contains("only on log widgets", nonLog.Message, StringComparison.Ordinal);
        Assert.True(byA.Ok, byA.Message);
        Assert.Equal(2, byA.WidgetRev);
        Assert.Equal("start\nnext", await ContentAsync(h, mine));
        Assert.Equal("owner line", await ContentAsync(h, owners));
    }

    [Fact]
    public async Task Update_OfAnUnknownWidgetOrCanvas_IsRefusedAsNotFound()
    {
        var h = await NewHarnessAsync();

        var widget = await h.Writer.UpdateAsync(h.User, ChatA, h.CanvasId, "nope", null, "x");
        var canvas = await h.Writer.UpdateAsync(h.User, ChatA, "nope", "nope", null, "x");

        Assert.Equal("Widget not found.", widget.Message);
        Assert.Equal("Canvas not found.", canvas.Message);
    }

    // The service's rules come through unchanged: validation, the title rule, the unknown canvas, the write rate limit.
    [Fact]
    public async Task Limits_AndValidation_AreTheServices()
    {
        var h = await NewHarnessAsync();

        var badStatus = await h.Writer.PushAsync(h.User, ChatA, h.CanvasId, "status", "S", "not json");
        var noTitle = await h.Writer.PushAsync(h.User, ChatA, h.CanvasId, "text", " ", "x");
        var unknown = await h.Writer.PushAsync(h.User, ChatA, "nope", "text", "t", "x");
        var tooBig = await h.Writer.PushAsync(h.User, ChatA, h.CanvasId, "text", "t", new string('x', CanvasLimits.MaxTextBytes + 1));

        Assert.All(new[] { badStatus, noTitle, unknown, tooBig }, r => Assert.False(r.Ok));
        Assert.Equal("Canvas not found.", unknown.Message);
        Assert.Empty((await h.Service.GetCanvasAsync(h.User, Owner, h.CanvasId)).Data!.Widgets);
    }

    [Fact]
    public async Task WriteRateLimit_IsTheServices_PerChatAuthor()
    {
        var h = await NewHarnessAsync();
        for (var i = 0; i < CanvasLimits.MaxWritesPerMinutePerKey; i++)
        {
            Assert.True((await h.Writer.PushAsync(h.User, ChatA, h.CanvasId, "text", "t" + i, "x")).Ok);
        }

        var over = await h.Writer.PushAsync(h.User, ChatA, h.CanvasId, "text", "over", "x");
        var other = await h.Writer.PushAsync(h.User, ChatB, h.CanvasId, "text", "other chat", "x");

        Assert.False(over.Ok);
        Assert.Contains("Too many canvas writes", over.Message, StringComparison.Ordinal);
        Assert.True(other.Ok, other.Message);
    }

    // AC1 end to end: the chat TOOLS over the real adapter and service.
    [Fact]
    public async Task Tools_OverTheRealAdapter_TwoChatsCannotTouchEachOthersWidgets()
    {
        var h = await NewHarnessAsync();
        var toolsA = new CanvasTools(h.Writer, NullLogger.Instance, "u/a", h.User, "a", () => "Ada");
        var toolsB = new CanvasTools(h.Writer, NullLogger.Instance, "u/b", h.User, "b", () => "Bo");

        var pushed = await CallAsync(toolsA, "canvas_push", new { canvasId = h.CanvasId, kind = "text", title = "A's note", content = "from A" });
        var widgetId = pushed.Split("widget ")[1].Split(' ')[0];
        var byB = await CallAsync(toolsB, "canvas_update", new { canvasId = h.CanvasId, widgetId, content = "from B" });
        var html = await CallAsync(toolsA, "canvas_push", new { canvasId = h.CanvasId, kind = "html", title = "x", content = "<script></script>" });

        Assert.Contains($"/canvas/?c={h.CanvasId}&w={widgetId}", pushed, StringComparison.Ordinal);
        Assert.Contains("someone else", byB, StringComparison.Ordinal);
        Assert.Contains("can't push", html, StringComparison.Ordinal);
        Assert.Equal("from A", await ContentAsync(h, widgetId));
        Assert.Single((await h.Service.GetCanvasAsync(h.User, Owner, h.CanvasId)).Data!.Widgets);
    }

    private static async Task<string> CallAsync(CanvasTools tools, string name, object args)
    {
        var turn = TurnContext.ForChat(false, interactive: true, broker: null);
        var arguments = new AIFunctionArguments();
        foreach (var property in System.Text.Json.JsonSerializer.SerializeToElement(args).EnumerateObject())
        {
            arguments[property.Name] = property.Value.Clone();
        }

        var function = (AIFunction)tools.Functions().Single(f => f.Name == name);
        return (await TurnContext.RunInAsync(turn, async () => await function.InvokeAsync(arguments)))!.ToString()!;
    }
}
