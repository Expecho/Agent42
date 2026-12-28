using System.Text;
using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans.Storage;

namespace Agent42.Tests;

/// <summary>
/// The question widget (ADR 0168): the schema and the canonical answer (pure), the grain state machine (first answer wins, bound to the
/// revision the owner saw, final, expiring), and the service rules (owner only, agent author reads, one blob left, no reword by others).
/// </summary>
public sealed class CanvasQuestionSpecTests
{
    private const string Choice = """{"prompt":"Deploy 1.4 to prod?","type":"choice","choices":[{"id":"yes","label":"Yes"},{"id":"no","label":"No"}],"expiresInMinutes":60}""";

    private const string Form = """
        {"prompt":"Details","type":"form","fields":[
          {"id":"ticket","label":"Ticket","kind":"text","required":true},
          {"id":"count","label":"Count","kind":"number"},
          {"id":"urgent","label":"Urgent","kind":"bool"},
          {"id":"env","label":"Env","kind":"select","options":["dev","prod"],"required":true}]}
        """;

    private static CanvasQuestionSpec Parse(string json)
    {
        Assert.True(CanvasQuestionSpec.TryParse(json, out var spec, out var error), error);
        return spec!;
    }

    private static string Canonical(CanvasQuestionSpec spec, string answerJson)
    {
        using var doc = JsonDocument.Parse(answerJson);
        Assert.True(spec.TryCanonicalAnswer(doc.RootElement, out var canonical, out var error), error);
        return canonical;
    }

    private static string Refusal(CanvasQuestionSpec spec, string answerJson)
    {
        using var doc = JsonDocument.Parse(answerJson);
        Assert.False(spec.TryCanonicalAnswer(doc.RootElement, out _, out var error));
        return error;
    }

    [Fact]
    public void AChoice_ParsesWithItsExpiry_AndADefaultWhenNoneIsGiven()
    {
        var spec = Parse(Choice);
        Assert.Equal(("choice", 60, 2), (spec.Type, spec.ExpiresInMinutes, spec.Choices.Count));
        Assert.Equal(CanvasLimits.DefaultQuestionExpiryMinutes, Parse(Choice.Replace(",\"expiresInMinutes\":60", "")).ExpiresInMinutes);
    }

    [Theory]
    [InlineData("""{"prompt":"x","type":"choice","choices":[{"id":"a","label":"A"}]}""")]
    [InlineData("""{"prompt":"x","type":"choice","choices":[{"id":"a","label":"A"},{"id":"a","label":"B"}]}""")]
    [InlineData("""{"prompt":"x","type":"choice","choices":[{"id":"A!","label":"A"},{"id":"b","label":"B"}]}""")]
    [InlineData("""{"prompt":"x","type":"choice","choices":[{"id":"a","label":"A"},{"id":"b","label":""}]}""")]
    [InlineData("""{"prompt":"","type":"choice","choices":[{"id":"a","label":"A"},{"id":"b","label":"B"}]}""")]
    [InlineData("""{"prompt":"x","type":"choice","choices":[{"id":"a","label":"A"},{"id":"b","label":"B"}],"expiresInMinutes":0}""")]
    [InlineData("""{"prompt":"x","type":"choice","choices":[{"id":"a","label":"A"},{"id":"b","label":"B"}],"expiresInMinutes":10081}""")]
    [InlineData("""{"prompt":"x","type":"choice","choices":[{"id":"a","label":"A"},{"id":"b","label":"B"}],"expiresInMinutes":1.5}""")]
    [InlineData("""{"prompt":"x","type":"poll","choices":[{"id":"a","label":"A"},{"id":"b","label":"B"}]}""")]
    [InlineData("""{"prompt":"x","type":"form","fields":[]}""")]
    [InlineData("""{"prompt":"x","type":"form","fields":[{"id":"p","label":"Password","kind":"password"}]}""")]
    [InlineData("""{"prompt":"x","type":"form","fields":[{"id":"f","label":"File","kind":"file"}]}""")]
    [InlineData("""{"prompt":"x","type":"form","fields":[{"id":"s","label":"S","kind":"select","options":["only"]}]}""")]
    [InlineData("""{"prompt":"x","type":"form","fields":[{"id":"t","label":"T","kind":"text","required":"yes"}]}""")]
    [InlineData("[]")]
    [InlineData("not json")]
    public void BadQuestions_AreRefused(string json)
    {
        Assert.False(CanvasQuestionSpec.TryParse(json, out _, out var error));
        Assert.NotEmpty(error);
    }

    [Fact]
    public void TheCaps_AreRefusedNotCut()
    {
        var longPrompt = "{\"prompt\":\"" + new string('p', 501) + "\",\"type\":\"choice\",\"choices\":[{\"id\":\"a\",\"label\":\"A\"},{\"id\":\"b\",\"label\":\"B\"}]}";
        var sevenChoices = "{\"prompt\":\"x\",\"type\":\"choice\",\"choices\":[" + string.Join(',', Enumerable.Range(0, 7).Select(i => $"{{\"id\":\"c{i}\",\"label\":\"C\"}}")) + "]}";
        var sixFields = "{\"prompt\":\"x\",\"type\":\"form\",\"fields\":[" + string.Join(',', Enumerable.Range(0, 6).Select(i => $"{{\"id\":\"f{i}\",\"label\":\"F\",\"kind\":\"text\"}}")) + "]}";
        var longLabel = "{\"prompt\":\"x\",\"type\":\"form\",\"fields\":[{\"id\":\"f\",\"label\":\"" + new string('l', 81) + "\",\"kind\":\"text\"}]}";

        foreach (var json in new[] { longPrompt, sevenChoices, sixFields, longLabel })
        {
            Assert.False(CanvasQuestionSpec.TryParse(json, out _, out _));
        }
    }

    [Fact]
    public void AChoiceAnswer_IsTheIdOfAChoice_InCanonicalForm()
    {
        var spec = Parse(Choice);
        Assert.Equal("""{"choice":"yes"}""", Canonical(spec, "\"yes\""));
        Assert.Contains("choices", Refusal(spec, "\"maybe\""));
        Assert.Contains("choices", Refusal(spec, "{\"choice\":\"yes\"}"));
    }

    [Fact]
    public void AFormAnswer_IsWrittenInSchemaOrder_WithOptionalBlanksOmitted()
    {
        var spec = Parse(Form);
        var canonical = Canonical(spec, """{"env":"prod","urgent":true,"count":12,"ticket":"A-1"}""");
        Assert.Equal("""{"values":{"ticket":"A-1","count":12,"urgent":true,"env":"prod"}}""", canonical);
        Assert.Equal("""{"values":{"ticket":"A-1","env":"dev"}}""", Canonical(spec, """{"ticket":"A-1","env":"dev","count":null}"""));
    }

    [Theory]
    [InlineData("""{"env":"prod"}""")]
    [InlineData("""{"ticket":"A-1"}""")]
    [InlineData("""{"ticket":"   ","env":"dev"}""")]
    [InlineData("""{"ticket":"A","env":"staging"}""")]
    [InlineData("""{"ticket":"A","env":"dev","count":"3"}""")]
    [InlineData("""{"ticket":"A","env":"dev","urgent":"yes"}""")]
    [InlineData("""{"ticket":"A","env":"dev","nope":1}""")]
    [InlineData("""{"ticket":"A","env":"dev","count":1e999}""")]
    [InlineData("""["A"]""")]
    public void BadFormAnswers_AreRefused(string answer)
    {
        var spec = Parse(Form);
        using var doc = JsonDocument.Parse(answer);
        Assert.False(spec.TryCanonicalAnswer(doc.RootElement, out _, out var error));
        Assert.NotEmpty(error);
    }

    [Fact]
    public void AValidFiveFieldForm_OfFiveHundredAsciiCharacters_FitsTheAnswerCap()
    {
        var fields = string.Join(',', Enumerable.Range(0, 5).Select(i => $"{{\"id\":\"t{i}\",\"label\":\"T\",\"kind\":\"text\"}}"));
        var spec = Parse("{\"prompt\":\"x\",\"type\":\"form\",\"fields\":[" + fields + "]}");
        var values = string.Join(',', Enumerable.Range(0, 5).Select(i => $"\"t{i}\":\"{new string('a', 500)}\""));

        var canonical = Canonical(spec, "{" + values + "}");

        Assert.True(Encoding.UTF8.GetByteCount(canonical) <= CanvasLimits.MaxQuestionAnswerBytes);
    }

    [Fact]
    public void AMultibyteFormOverTheAnswerCap_IsRefusedWithAMessage_NeverCut()
    {
        var fields = string.Join(',', Enumerable.Range(0, 5).Select(i => $"{{\"id\":\"t{i}\",\"label\":\"T\",\"kind\":\"text\"}}"));
        var spec = Parse("{\"prompt\":\"x\",\"type\":\"form\",\"fields\":[" + fields + "]}");
        var values = string.Join(',', Enumerable.Range(0, 5).Select(i => $"\"t{i}\":\"{new string('中', 500)}\""));

        Assert.Contains("larger than 4 KB", Refusal(spec, "{" + values + "}"));
        Assert.Contains("not valid", Refusal(spec, "{\"t0\":\"" + new string('a', 501) + "\"}"));
    }

    [Fact]
    public void TheStateIsDerived_AnAnswerWinsThenExpiryThenOpen()
    {
        var now = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        var open = new CanvasWidgetRecord { ExpiresUtc = now.AddMinutes(1) };
        Assert.Equal("open", CanvasQuestionStates.Of(open, now));
        Assert.Equal("expired", CanvasQuestionStates.Of(open, now.AddMinutes(1)));
        open.QuestionState = "answered";
        Assert.Equal("answered", CanvasQuestionStates.Of(open, now.AddDays(9)));
    }
}

/// <summary>The grain state machine of a question (ADR 0168), on a real grain.</summary>
public sealed class CanvasQuestionGrainTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private ICanvasGrain Canvas(string user, string id) => Cluster.GrainFactory.GetGrain<ICanvasGrain>(CanvasKeys.GrainKey(user, id));

    private static CanvasWidgetRecord Question(string id, DateTimeOffset? expires = null)
    {
        var w = new CanvasWidgetRecord
        {
            Id = id,
            Kind = "question",
            Title = "q",
            W = 4,
            H = 4,
            Rev = 1,
            ContentBlobKey = CanvasKeys.BlobKey("u", "c", id, 1),
            ContentBytes = 10,
            ExpiresUtc = expires ?? DateTimeOffset.UtcNow.AddHours(1),
        };
        w.SetAuthor(new CanvasAuthor("agent-1", "Scout", CanvasAuthorKind.Agent));
        return w;
    }

    private async Task<ICanvasGrain> NewAsync(string name, params CanvasWidgetRecord[] widgets)
    {
        var grain = Canvas("cq-" + name, "c1");
        await grain.CreateAsync("Board");
        foreach (var w in widgets)
        {
            Assert.True((await grain.AddWidgetAsync(w)).Ok);
        }

        return grain;
    }

    [Fact]
    public async Task TheFirstAnswerWins_AndIsFinal_AndARepeatIsIdempotent()
    {
        var grain = await NewAsync("first", Question("q1"));

        var first = await grain.AnswerAsync("q1", 1, """{"choice":"yes"}""", declined: false);
        var again = await grain.AnswerAsync("q1", 1, """{"choice":"yes"}""", declined: false);
        var different = await grain.AnswerAsync("q1", 1, """{"choice":"no"}""", declined: false);
        var decline = await grain.AnswerAsync("q1", 1, "", declined: true);

        Assert.True(first.Ok);
        Assert.Equal(("answered", 1, """{"choice":"yes"}"""), (first.Widget!.QuestionState, first.Widget.AnsweredRev, first.Widget.Answer));
        Assert.NotEqual(default, first.Widget.AnsweredUtc);
        Assert.True(again.Ok);
        Assert.Equal(first.CanvasRev, again.CanvasRev);
        Assert.Equal(CanvasWriteStatus.Answered, different.Status);
        Assert.Equal(CanvasWriteStatus.Answered, decline.Status);
        Assert.Equal("""{"choice":"yes"}""", (await grain.GetAsync()).Widgets.Single().Answer);
    }

    [Fact]
    public async Task ADeclineIsFinalToo()
    {
        var grain = await NewAsync("decline", Question("q1"));

        var declined = await grain.AnswerAsync("q1", 1, "", declined: true);
        var late = await grain.AnswerAsync("q1", 1, """{"choice":"yes"}""", declined: false);

        Assert.Equal("declined", declined.Widget!.QuestionState);
        Assert.Equal(CanvasWriteStatus.Answered, late.Status);
    }

    [Fact]
    public async Task AnAnswerForAStaleRevision_IsRefused_AndNothingIsStored()
    {
        var grain = await NewAsync("stale", Question("q1"));
        Assert.True((await grain.UpdateWidgetAsync("q1", new CanvasWidgetUpdate { ContentBlobKey = "u/c/q1/2", ContentBytes = 12 })).Ok);

        var result = await grain.AnswerAsync("q1", 1, """{"choice":"yes"}""", declined: false);

        Assert.Equal(CanvasWriteStatus.Conflict, result.Status);
        Assert.Equal("", (await grain.GetAsync()).Widgets.Single().QuestionState);
        Assert.Equal(CanvasWriteStatus.Ok, (await grain.AnswerAsync("q1", 2, """{"choice":"yes"}""", declined: false)).Status);
    }

    [Fact]
    public async Task AnExpiredQuestion_CannotBeAnsweredOrDeclined()
    {
        var grain = await NewAsync("expired", Question("q1", DateTimeOffset.UtcNow.AddMinutes(-1)));

        Assert.Equal(CanvasWriteStatus.Expired, (await grain.AnswerAsync("q1", 1, """{"choice":"yes"}""", declined: false)).Status);
        Assert.Equal(CanvasWriteStatus.Expired, (await grain.AnswerAsync("q1", 1, "", declined: true)).Status);
    }

    [Fact]
    public async Task AnAnsweredQuestion_RefusesAContentUpdate_ButTakesATitle()
    {
        var grain = await NewAsync("frozen", Question("q1"));
        await grain.AnswerAsync("q1", 1, """{"choice":"yes"}""", declined: false);

        var content = await grain.UpdateWidgetAsync("q1", new CanvasWidgetUpdate { ContentBlobKey = "u/c/q1/2", ContentBytes = 12 });
        var title = await grain.UpdateWidgetAsync("q1", new CanvasWidgetUpdate { Title = "renamed" });

        Assert.Equal(CanvasWriteStatus.Answered, content.Status);
        Assert.True(title.Ok);
        var widget = (await grain.GetAsync()).Widgets.Single();
        Assert.Equal((1, "renamed"), (widget.Rev, widget.Title));
    }

    [Fact]
    public async Task UpdatingAnOpenQuestion_KeepsNoRevisions_OrphansTheOldBlob_AndNeverMovesTheExpiry()
    {
        var expires = DateTimeOffset.UtcNow.AddHours(2);
        var grain = await NewAsync("open-update", Question("q1", expires));

        var updated = await grain.UpdateWidgetAsync("q1", new CanvasWidgetUpdate { ContentBlobKey = "u/c/q1/2", ContentBytes = 12 });

        Assert.True(updated.Ok);
        Assert.Equal([CanvasKeys.BlobKey("u", "c", "q1", 1)], updated.OrphanedBlobKeys);
        var widget = (await grain.GetAsync()).Widgets.Single();
        Assert.Empty(widget.Revisions);
        Assert.Equal(expires, widget.ExpiresUtc);
        Assert.Equal(12L, widget.StoredBytes());
    }

    [Fact]
    public async Task RemovingAQuestion_DropsItsAnswer()
    {
        var grain = await NewAsync("remove", Question("q1"));
        await grain.AnswerAsync("q1", 1, """{"choice":"yes"}""", declined: false);

        Assert.True((await grain.RemoveWidgetAsync("q1")).Ok);
        Assert.Equal(CanvasWriteStatus.NotFound, (await grain.AnswerAsync("q1", 1, """{"choice":"yes"}""", declined: false)).Status);
        Assert.True((await grain.AddWidgetAsync(Question("q1"))).Ok);
        Assert.Equal("", (await grain.GetAsync()).Widgets.Single().Answer);
    }

    [Fact]
    public async Task OnlyTenQuestionsMayBeOpen_AnAnsweredOrExpiredOneFreesASlot()
    {
        var grain = await NewAsync("cap", Enumerable.Range(0, CanvasLimits.MaxOpenQuestionsPerCanvas).Select(i => Question("q" + i)).ToArray());

        Assert.Equal(CanvasWriteStatus.QuestionLimit, (await grain.AddWidgetAsync(Question("extra"))).Status);
        await grain.AnswerAsync("q0", 1, "", declined: true);
        Assert.True((await grain.AddWidgetAsync(Question("extra"))).Ok);
        Assert.Equal(CanvasWriteStatus.QuestionLimit, (await grain.AddWidgetAsync(Question("extra2"))).Status);
    }

    // The answer lives on the widget record: 100 questions at the 4 KB answer cap must stay far under the 2 MB Cosmos item.
    [Fact]
    public void TheCanvasState_AtMaxQuestionsWithMaxAnswers_StaysUnderOneMegabyte()
    {
        var serializer = Cluster.GetSiloServiceProvider(Cluster.Primary.SiloAddress).GetRequiredService<IGrainStorageSerializer>();
        var answer = "{\"values\":{\"t\":\"" + new string('a', CanvasLimits.MaxQuestionAnswerBytes - 20) + "\"}}";
        var state = new CanvasState { Title = new string('t', 100), Created = DateTimeOffset.UtcNow, Rev = 999, LastWriteUtc = DateTimeOffset.UtcNow };
        for (var i = 0; i < CanvasLimits.MaxWidgetsPerCanvas; i++)
        {
            state.Widgets.Add(new CanvasWidgetRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                Kind = "question",
                Title = new string('w', 100),
                AuthorId = Guid.NewGuid().ToString(),
                AuthorName = new string('n', 100),
                AuthorKind = "Agent",
                Rev = 50,
                ContentBlobKey = CanvasKeys.BlobKey("u", "c", "w", 50),
                ContentBytes = 2000,
                ContentWhenUtc = DateTimeOffset.UtcNow,
                Answer = answer,
                AnsweredUtc = DateTimeOffset.UtcNow,
                ExpiresUtc = DateTimeOffset.UtcNow,
                QuestionState = "answered",
                AnsweredRev = 50,
            });
        }

        var json = serializer.Serialize(state).ToString();

        Assert.True(json.Length < 1024 * 1024, $"The serialised canvas was {json.Length} bytes.");
    }

    [Fact]
    public async Task AnswerOnAWidgetThatIsNotAQuestion_IsNotFound()
    {
        var text = Question("t1");
        text.Kind = "text";
        var grain = await NewAsync("not-q", text);

        Assert.Equal(CanvasWriteStatus.NotFound, (await grain.AnswerAsync("t1", 1, "x", declined: false)).Status);
        Assert.Equal(CanvasWriteStatus.NotFound, (await grain.AnswerAsync("nope", 1, "x", declined: false)).Status);
    }
}

/// <summary>The service rules of a question (ADR 0168): who may answer, who may read, what a write leaves behind.</summary>
public sealed class CanvasQuestionServiceTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private static readonly CanvasAuthor Owner = new("owner", "Owner", CanvasAuthorKind.Owner);

    private const string Choice = """{"prompt":"Deploy 1.4 to prod?","type":"choice","choices":[{"id":"yes","label":"Yes"},{"id":"no","label":"No"}],"expiresInMinutes":60}""";

    private sealed record Harness(string User, CanvasService Service, InMemoryCanvasBlobs Blobs, CanvasEventHub Hub, IGrainFactory Factory)
    {
        public ICanvasGrain Grain(string canvas) => Factory.GetGrain<ICanvasGrain>(CanvasKeys.GrainKey(User, canvas));

        public async Task<string> NewCanvasAsync() => (await Service.CreateCanvasAsync(User, Owner, "Board")).Data!.Id;

        public async Task<CanvasAuthor> NewAgentAsync(string name)
        {
            var saved = await Factory.GetGrain<ICanvasAgentRegistryGrain>(User).MintAsync(new CanvasAgentSpec { Name = name, AllCanvases = true });
            return new CanvasAuthor(saved.Agent!.Id, name, CanvasAuthorKind.Agent);
        }

        public async Task<CanvasWidgetRecord> AskAsync(string canvas, CanvasAuthor agent, string content = Choice)
        {
            var added = await Service.AddWidgetAsync(User, agent, canvas, "question", "Deploy?", content);
            Assert.True(added.Ok, added.Message);
            return added.Data!.Widget!;
        }

        public Task<CanvasResult<CanvasChange>> AnswerAsync(string canvas, string widget, int rev, string json, CanvasAuthor? author = null)
        {
            using var doc = JsonDocument.Parse(json);
            return Service.AnswerQuestionAsync(User, author ?? Owner, canvas, widget, rev, doc.RootElement.Clone(), declined: false);
        }
    }

    private Harness NewHarness(IOfficeActivity? office = null)
    {
        var blobs = new InMemoryCanvasBlobs();
        var hub = new CanvasEventHub();
        var service = new CanvasService(new CanvasGrains(Cluster.GrainFactory), blobs, hub, new CanvasWriteLimiter(), NullLogger<CanvasService>.Instance, office: office);
        return new Harness("cqs-" + Guid.NewGuid().ToString("N"), service, blobs, hub, Cluster.GrainFactory);
    }

    // ---- the virtual office (ADR 0173) ----

    [Fact]
    public async Task Office_AgentWrite_ReportsWorkingAtTheWhiteboard_WithTheKindAsItsLabel()
    {
        var office = new RecordingOffice();
        var h = NewHarness(office);
        var canvas = await h.NewCanvasAsync();
        var agent = await h.NewAgentAsync("Scout");

        var added = await h.Service.AddWidgetAsync(h.User, agent, canvas, "markdown", "SECRET-TITLE", "SECRET content");
        Assert.True(added.Ok, added.Message);

        var (user, signal) = Assert.Single(office.Reports);
        Assert.Equal(h.User, user);
        Assert.Equal(OfficeIds.CanvasAgent(agent.Id), signal.AvatarId);
        Assert.Equal((OfficeStates.Working, OfficeStations.Whiteboard, "markdown"), (signal.State, signal.Station, signal.Label));
        Assert.Equal(OfficeIds.CanvasRef(canvas, added.Data!.Widget!.Id), signal.Ref);
        Assert.DoesNotContain("SECRET", System.Text.Json.JsonSerializer.Serialize(signal));
    }

    [Fact]
    public async Task Office_OwnerWrite_ReportsNothing()
    {
        var office = new RecordingOffice();
        var h = NewHarness(office);
        var canvas = await h.NewCanvasAsync();

        var added = await h.Service.AddWidgetAsync(h.User, Owner, canvas, "markdown", "Mine", "text");

        Assert.True(added.Ok, added.Message);
        Assert.Empty(office.Signals);
    }

    [Fact]
    public async Task Office_OpenQuestion_Waits_AndTheAnswerSendsTheAskerBack()
    {
        var office = new RecordingOffice();
        var h = NewHarness(office);
        var canvas = await h.NewCanvasAsync();
        var agent = await h.NewAgentAsync("Scout");

        var question = await h.AskAsync(canvas, agent);
        var waiting = Assert.Single(office.Signals);
        Assert.Equal((OfficeStates.Waiting, OfficeStations.UserDesk, "Waiting for you"), (waiting.State, waiting.Station, waiting.Label));
        Assert.DoesNotContain("Deploy", System.Text.Json.JsonSerializer.Serialize(waiting));

        var answered = await h.AnswerAsync(canvas, question.Id, 1, "\"yes\"");
        Assert.True(answered.Ok, answered.Message);

        Assert.Equal(OfficeStates.Idle, office.Signals[^1].State);
        Assert.Equal(OfficeIds.CanvasAgent(agent.Id), office.Signals[^1].AvatarId);
    }

    [Fact]
    public async Task Office_ADeclinedQuestion_SendsTheAskerBack()
    {
        var office = new RecordingOffice();
        var h = NewHarness(office);
        var canvas = await h.NewCanvasAsync();
        var question = await h.AskAsync(canvas, await h.NewAgentAsync("Scout"));

        var declined = await h.Service.AnswerQuestionAsync(h.User, Owner, canvas, question.Id, 1, null, declined: true);

        Assert.True(declined.Ok, declined.Message);
        Assert.Equal(OfficeStates.Idle, office.Signals[^1].State);
    }

    [Fact]
    public async Task Office_AThrowingOffice_NeverFailsAWrite()
    {
        var h = NewHarness(new RecordingOffice { Throw = true });
        var canvas = await h.NewCanvasAsync();
        var agent = await h.NewAgentAsync("Scout");

        var added = await h.Service.AddWidgetAsync(h.User, agent, canvas, "markdown", "T", "text");

        Assert.True(added.Ok, added.Message);
    }

    [Fact]
    public async Task AskingStampsTheExpiryOnce_FromTheContent()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var agent = await h.NewAgentAsync("Scout");
        var before = DateTimeOffset.UtcNow;

        var asked = await h.AskAsync(canvas, agent);

        Assert.InRange(asked.ExpiresUtc, before.AddMinutes(59), DateTimeOffset.UtcNow.AddMinutes(61));
        var reworded = Choice.Replace("1.4", "1.5").Replace("\"expiresInMinutes\":60", "\"expiresInMinutes\":5000");
        var updated = await h.Service.UpdateWidgetAsync(h.User, agent, canvas, asked.Id, null, reworded);
        Assert.True(updated.Ok, updated.Message);
        Assert.Equal(asked.ExpiresUtc, (await h.Grain(canvas).GetAsync()).Widgets.Single().ExpiresUtc);
        Assert.Equal([updated.Data!.Widget!.ContentBlobKey], h.Blobs.Keys);
    }

    [Fact]
    public async Task TheOwnerAnswers_TheAnswerIsStoredCanonically_AndAWidgetAnsweredEventIsPublished()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var question = await h.AskAsync(canvas, await h.NewAgentAsync("Scout"));
        var key = CanvasService.StreamKey(h.User, canvas);
        var sub = (await h.Hub.SubscribeAsync(key, h.User, _ => h.Grain(canvas).GetAsync())).Subscription!;

        var answered = await h.AnswerAsync(canvas, question.Id, 1, "\"yes\"");
        await sub.DisposeAsync();

        Assert.True(answered.Ok, answered.Message);
        var events = new List<CanvasEvent>();
        await foreach (var item in sub.ReadAsync())
        {
            if (item.Event is { } e)
            {
                events.Add(e);
            }
        }

        var published = Assert.Single(events);
        Assert.Equal(CanvasEventTypes.WidgetAnswered, published.Type);
        Assert.Equal("answered", published.Widget!.QuestionState);
        var read = await h.Service.GetAnswerAsync(h.User, Owner, canvas, question.Id);
        Assert.Equal(("answered", """{"choice":"yes"}""", 1), (read.Data!.Status, read.Data.AnswerJson, read.Data.AnsweredRev));
    }

    [Fact]
    public async Task OnlyTheOwnerAnswers_NotAnAgent_NotAChat_NotAnotherUser()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var scout = await h.NewAgentAsync("Scout");
        var question = await h.AskAsync(canvas, scout);

        var byAgent = await h.AnswerAsync(canvas, question.Id, 1, "\"yes\"", scout);
        var byChat = await h.AnswerAsync(canvas, question.Id, 1, "\"yes\"", new CanvasAuthor("chat:x", "Chat", CanvasAuthorKind.Chat));
        using var doc = JsonDocument.Parse("\"yes\"");
        var otherUser = await h.Service.AnswerQuestionAsync("someone-else", Owner, canvas, question.Id, 1, doc.RootElement, declined: false);

        Assert.Equal(CanvasOutcome.Forbidden, byAgent.Status);
        Assert.Equal(CanvasOutcome.Forbidden, byChat.Status);
        Assert.Equal(CanvasOutcome.NotFound, otherUser.Status);
        Assert.Equal("open", (await h.Service.GetAnswerAsync(h.User, Owner, canvas, question.Id)).Data!.Status);
    }

    [Fact]
    public async Task AStaleRevisionIsAConflict_ABadAnswerIsInvalid_ADifferentSecondAnswerIsAConflict_TheSameIsOk()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var scout = await h.NewAgentAsync("Scout");
        var question = await h.AskAsync(canvas, scout);
        await h.Service.UpdateWidgetAsync(h.User, scout, canvas, question.Id, null, Choice.Replace("1.4", "9.9"));

        Assert.Equal(CanvasOutcome.Conflict, (await h.AnswerAsync(canvas, question.Id, 1, "\"yes\"")).Status);
        Assert.Equal(CanvasOutcome.Invalid, (await h.AnswerAsync(canvas, question.Id, 2, "\"maybe\"")).Status);
        Assert.True((await h.AnswerAsync(canvas, question.Id, 2, "\"yes\"")).Ok);
        Assert.True((await h.AnswerAsync(canvas, question.Id, 2, "\"yes\"")).Ok);
        Assert.Equal(CanvasOutcome.Conflict, (await h.AnswerAsync(canvas, question.Id, 2, "\"no\"")).Status);
        Assert.Equal("""{"choice":"yes"}""", (await h.Service.GetAnswerAsync(h.User, Owner, canvas, question.Id)).Data!.AnswerJson);
    }

    [Fact]
    public async Task Declining_IsFinal_AndTheAgentReadsDeclined()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var scout = await h.NewAgentAsync("Scout");
        var question = await h.AskAsync(canvas, scout);

        var declined = await h.Service.AnswerQuestionAsync(h.User, Owner, canvas, question.Id, 1, null, declined: true);

        Assert.True(declined.Ok, declined.Message);
        var read = await h.Service.GetAnswerAsync(h.User, scout, canvas, question.Id);
        Assert.Equal(("declined", null, 1), (read.Data!.Status, read.Data.AnswerJson, read.Data.AnsweredRev));
        Assert.Equal(CanvasOutcome.Conflict, (await h.AnswerAsync(canvas, question.Id, 1, "\"yes\"")).Status);
    }

    [Fact]
    public async Task AnAnsweredQuestion_CannotBeReworded_AndTheRefusedBlobIsDiscarded()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var scout = await h.NewAgentAsync("Scout");
        var question = await h.AskAsync(canvas, scout);
        await h.AnswerAsync(canvas, question.Id, 1, "\"yes\"");

        var reword = await h.Service.UpdateWidgetAsync(h.User, scout, canvas, question.Id, null, Choice.Replace("1.4", "2.0"));

        Assert.Equal(CanvasOutcome.Conflict, reword.Status);
        Assert.Single(h.Blobs.Keys);
        Assert.True((await h.Service.UpdateWidgetAsync(h.User, scout, canvas, question.Id, "New title", null)).Ok);
    }

    [Fact]
    public async Task OnlyTheAskingAgentMayReword_NotTheOwner_NotAnotherAgent()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var scout = await h.NewAgentAsync("Scout");
        var other = await h.NewAgentAsync("Other");
        var question = await h.AskAsync(canvas, scout);

        var byOwner = await h.Service.UpdateWidgetAsync(h.User, Owner, canvas, question.Id, null, Choice.Replace("1.4", "evil"));
        var byOther = await h.Service.UpdateWidgetAsync(h.User, other, canvas, question.Id, null, Choice.Replace("1.4", "evil"));

        Assert.Equal(CanvasOutcome.Forbidden, byOwner.Status);
        Assert.Equal(CanvasOutcome.Forbidden, byOther.Status);
        Assert.Single(h.Blobs.Keys);
    }

    [Fact]
    public async Task OnlyTheAuthorAgentReadsTheAnswer_OthersGetTheUnknownWidgetRefusal()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var scout = await h.NewAgentAsync("Scout");
        var other = await h.NewAgentAsync("Other");
        var question = await h.AskAsync(canvas, scout);
        await h.AnswerAsync(canvas, question.Id, 1, "\"no\"");

        var mine = await h.Service.GetAnswerAsync(h.User, scout, canvas, question.Id);
        var theirs = await h.Service.GetAnswerAsync(h.User, other, canvas, question.Id);
        var unknown = await h.Service.GetAnswerAsync(h.User, other, canvas, "nope");
        var chat = await h.Service.GetAnswerAsync(h.User, new CanvasAuthor("chat:x", "Chat", CanvasAuthorKind.Chat), canvas, question.Id);

        Assert.Equal("""{"choice":"no"}""", mine.Data!.AnswerJson);
        Assert.Equal((CanvasOutcome.NotFound, unknown.Message), (theirs.Status, theirs.Message));
        Assert.Equal(CanvasOutcome.NotFound, chat.Status);
    }

    [Fact]
    public async Task AnExpiredQuestion_ReadsExpired_AndRefusesAnAnswer()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var expired = new CanvasWidgetRecord
        {
            Id = "q1",
            Kind = "question",
            Title = "q",
            W = 4,
            H = 4,
            Rev = 1,
            ContentBlobKey = CanvasKeys.BlobKey(h.User, canvas, "q1", 1),
            ContentBytes = Choice.Length,
            ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
        };
        await h.Blobs.PutAsync(expired.ContentBlobKey, Encoding.UTF8.GetBytes(Choice));
        await h.Grain(canvas).AddWidgetAsync(expired);

        Assert.Equal("expired", (await h.Service.GetAnswerAsync(h.User, Owner, canvas, "q1")).Data!.Status);
        Assert.Equal(CanvasOutcome.Conflict, (await h.AnswerAsync(canvas, "q1", 1, "\"yes\"")).Status);
    }

    [Fact]
    public async Task TheOpenQuestionCap_IsRefusedAsALimit()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var scout = await h.NewAgentAsync("Scout");
        for (var i = 0; i < CanvasLimits.MaxOpenQuestionsPerCanvas; i++)
        {
            await h.AskAsync(canvas, scout);
        }

        var over = await h.Service.AddWidgetAsync(h.User, scout, canvas, "question", "one more", Choice);

        Assert.Equal(CanvasOutcome.LimitReached, over.Status);
        Assert.Equal(CanvasLimits.MaxOpenQuestionsPerCanvas, h.Blobs.Keys.Count);
    }

    [Fact]
    public async Task AQuestionKeepsExactlyOneBlob_AfterRepeatedUpdatesOfAnOpenQuestion()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var scout = await h.NewAgentAsync("Scout");
        var question = await h.AskAsync(canvas, scout);

        for (var i = 0; i < 4; i++)
        {
            var update = await h.Service.UpdateWidgetAsync(h.User, scout, canvas, question.Id, null, Choice.Replace("1.4", "1." + (5 + i)));
            Assert.True(update.Ok, update.Message);
        }

        var record = (await h.Grain(canvas).GetAsync()).Widgets.Single();
        Assert.Equal([record.ContentBlobKey], h.Blobs.Keys);
        Assert.Empty(record.Revisions);
        Assert.Equal(5, record.Rev);
    }
}

/// <summary>The <c>frame-ancestors</c> header of the owner canvas page (ADR 0168): the middleware itself, and that both hosts install it before the static files.</summary>
public sealed class CanvasPageHeadersTests
{
    [Theory]
    [InlineData("/canvas/", true)]
    [InlineData("/canvas", true)]
    [InlineData("/Canvas/canvas.js", true)]
    [InlineData("/office/", true)]
    [InlineData("/office", true)]
    [InlineData("/api/office/snapshot", false)]
    [InlineData("/canvasx/", false)]
    [InlineData("/shared/canvas.html", false)]
    [InlineData("/fleet/", false)]
    [InlineData("/api/canvases", false)]
    public async Task TheHeader_IsSetForTheOwnersPagesOnly(string path, bool expected)
    {
        var app = new Microsoft.AspNetCore.Builder.ApplicationBuilder(new ServiceCollection().BuildServiceProvider());
        app.UseCanvasPageHeaders();
        var pipeline = app.Build();
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Path = path;

        await pipeline(context);

        Assert.Equal(expected, context.Response.Headers.ContentSecurityPolicy.ToString() == CanvasPageHeaders.FrameAncestors);
        Assert.Equal(expected, context.Response.Headers.ContainsKey("Content-Security-Policy"));
    }

    [Theory]
    [InlineData("src/Agent42.Backend/Program.cs")]
    [InlineData("tools/Agent42.DevHost/Program.cs")]
    public void EveryHost_InstallsTheHeader_BeforeTheStaticFiles(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Agent42.slnx")))
        {
            dir = dir.Parent;
        }

        var source = File.ReadAllText(Path.Combine(dir!.FullName, relative.Replace('/', Path.DirectorySeparatorChar)));
        var header = source.IndexOf("app.UseCanvasPageHeaders();", StringComparison.Ordinal);
        Assert.True(header >= 0, relative + " does not install the canvas page header.");
        Assert.True(header < source.IndexOf("app.UseDefaultFiles();", StringComparison.Ordinal), relative + " installs it after the static files.");
    }
}
