using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.DependencyInjection;

namespace Agent42.Tests;

/// <summary>
/// The eval runner (ADR 0172): one ephemeral turn per run on a bound-then-purged throwaway conversation, judged by
/// deterministic assertions. Driven against the shared test cluster with <see cref="FakeChatClient"/>; every test owns a
/// userId because the per-user "one eval at a time" gate is process-wide.
/// </summary>
public sealed class AgentEvalRunnerTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private static readonly EvalRunOptions Quick = new(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2));

    private IServiceProvider SiloServices => Cluster.GetSiloServiceProvider(Cluster.Silos[0].SiloAddress);

    private static string NewUser() => $"eval-{Guid.NewGuid():n}";

    private static AgentDefinition Agent(string model = TestSiloConfigurator.DefaultModel, string? kind = null, string name = "Evaled")
        => new("agent-eval", name, "", model, "You are evaled.", default, default, Kind: kind);

    private static EvalCase Case(string prompt, params EvalAssertion[] assertions)
        => new("case-1", "case", prompt, assertions.ToList());

    private Task<EvalRunReport> RunAsync(string user, AgentDefinition agent, EvalRunOptions? options, params EvalCase[] cases)
        => AgentEvalRunner.RunAsync(Cluster.GrainFactory, SiloServices, new EvalRunRequest(user, agent, cases), options ?? Quick);

    // ADR 0177: the gate is a cluster lease, so a run that another replica holds refuses this one, and the lease is given back afterwards.
    [Fact]
    public async Task EvalGate_AcrossReplicas()
    {
        var user = NewUser();
        var lease = Cluster.GrainFactory.GetGrain<IClusterLeaseGrain>("eval-run:" + user);
        // Held under the name a fixed-holder implementation would use ("run"): a second run must still be refused.
        Assert.True(await lease.TryAcquireAsync("run", TimeSpan.FromMinutes(5)));

        var refused = await RunAsync(user, Agent(), null, Case("hi", new EvalAssertion("answerContains", Value: "Hello")));

        Assert.Equal(AgentEvalRunner.InProgress, refused.Refusal);
        Assert.False(AgentEvalRunner.IsRunning(user)); // this replica did not keep its own flag after losing the lease

        await lease.ReleaseAsync("run");
        var ran = await RunAsync(user, Agent(), null, Case("hi", new EvalAssertion("answerContains", Value: "Hello")));
        Assert.Null(ran.Refusal);
        await TestWait.WaitUntilAsync(async () => !await lease.IsHeldAsync(), "the eval lease to be given back");
    }

    // AC7/AC1: the trajectory (tool name, arguments, result) is captured and asserted on.
    [Fact]
    public async Task EvalRun_CapturesTrajectory_AndPasses()
    {
        var prompt = FakeChatClient.CallToolPrompt(ToolCatalog.AlwaysOnDateTool, new { });

        var report = await RunAsync(NewUser(), Agent(), null, Case(
            prompt,
            new EvalAssertion("toolCalled", ToolCatalog.AlwaysOnDateTool),
            new EvalAssertion("maxToolCalls", Number: 3),
            new EvalAssertion("toolNotCalled", "web_search")));

        Assert.Null(report.Refusal);
        var c = Assert.Single(report.Cases);
        Assert.Equal((1, 1, 0, 0), (c.Runs, c.Passes, c.Failures, c.Errors));
        Assert.All(c.Assertions, t => Assert.Equal(1, t.Passes));
        Assert.Null(c.FirstFailure);
    }

    [Fact]
    public async Task EvalRun_FailingAssertion_ReportsTheFirstFailingTrajectory()
    {
        var report = await RunAsync(NewUser(), Agent(), null, Case(
            "just say hi", new EvalAssertion("toolCalled", ToolCatalog.AlwaysOnDateTool)) with
        { Repeats = 2 });

        var c = Assert.Single(report.Cases);
        Assert.Equal((2, 0, 2, 0), (c.Runs, c.Passes, c.Failures, c.Errors));
        Assert.NotNull(c.FirstFailure);
        Assert.False(string.IsNullOrEmpty(c.FirstFailure!.Answer));
        Assert.Single(c.FirstFailure.Reasons);
    }

    // AC5: a run leaves nothing behind. The conversation is never listed, and a fresh activation finds no binding.
    [Fact]
    public async Task EvalRun_LeavesNothingBehind()
    {
        var user = NewUser();

        await RunAsync(user, Agent(), null, Case("hi", new EvalAssertion("answerContains", Value: "Hello")));

        Assert.Empty(await Cluster.GrainFactory.GetGrain<IConversationIndexGrain>(user).GetConversationsAsync());
        Assert.False(AgentEvalRunner.IsRunning(user));
    }

    // AC6: a provider fault is errored, never failed, and does not abort the other runs.
    [Fact]
    public async Task EvalRun_ProviderFault_IsErroredNotFailed()
    {
        var report = await RunAsync(NewUser(), Agent(), null,
            Case(FakeChatClient.FaultingStreamMarker, new EvalAssertion("answerContains", Value: "zzz")),
            Case("hi", new EvalAssertion("answerContains", Value: "Hello")) with { Id = "case-2" });

        var faulted = report.Cases[0];
        Assert.Equal((1, 0, 0, 1), (faulted.Runs, faulted.Passes, faulted.Failures, faulted.Errors));
        Assert.DoesNotContain("secret-deployment", faulted.ErrorReason, StringComparison.Ordinal);
        Assert.Equal(1, report.Cases[1].Passes);
    }

    // AC6: the "no provider" notice reads like an answer, so the runner reports it as an error by this marker. The test
    // host always has a default model, so the branch itself is not reachable here; the marker is pinned to the real notice.
    [Fact]
    public void NoProviderMarker_IsThePrefixOfTheGrainsNotice()
        => Assert.Contains(
            AgentEvalRunner.NoProviderMarker,
            System.Reflection.Assembly.GetAssembly(typeof(AgentGrain))!
                .GetType(typeof(AgentGrain).FullName!)!
                .GetMethod("NoProviderEvents", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .Invoke(null, null) is AgentStreamEvent[] events ? events[0].Text : null,
            StringComparison.Ordinal);

    // AC6b: a hung provider. The wait is bounded, the per-user gate stays held until the drain finishes (a second run
    // is refused meanwhile), and the gate frees only after the turn is released.
    [Fact]
    public async Task EvalRun_HungProvider_HoldsGateAndPurgesAfter()
    {
        var user = NewUser();
        var gates = Cluster.Silos.Select(s => Cluster.GetSiloServiceProvider(s.SiloAddress).GetRequiredService<FakeChatClient>().OpenStreamGate(0)).ToList();
        try
        {
            var report = await RunAsync(user, Agent(), new EvalRunOptions(TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(30)),
                Case("hi", new EvalAssertion("answerContains", Value: "Hello")));

            var c = Assert.Single(report.Cases);
            Assert.Equal(1, c.Errors);
            Assert.Contains("timed out", c.ErrorReason, StringComparison.Ordinal);

            // The request returned, but the drain has not: the gate is held, and a second run is refused.
            Assert.True(AgentEvalRunner.IsRunning(user));
            var second = await RunAsync(user, Agent(), null, Case("hi"));
            Assert.Contains("already in progress", second.Refusal, StringComparison.Ordinal);
        }
        finally
        {
            foreach (var silo in Cluster.Silos)
            {
                Cluster.GetSiloServiceProvider(silo.SiloAddress).GetRequiredService<FakeChatClient>().CloseStreamGate();
            }
        }

        await TestWait.WaitUntilAsync(() => !AgentEvalRunner.IsRunning(user), "the eval gate to free once the drain finished");
        Assert.NotNull(gates);
    }

    // AC6c / AC11: refused before any model call.
    [Fact]
    public async Task EvalRun_ImageModelAgent_Refused()
    {
        var report = await RunAsync(NewUser(), Agent(model: TestSiloConfigurator.ImageModel), null, Case("hi"));

        Assert.Contains("image", report.Refusal, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(report.Cases);
    }

    [Fact]
    public async Task EvalRun_CopilotKind_NotSupported()
    {
        var report = await RunAsync(NewUser(), Agent(kind: AgentKinds.Copilot), null, Case("hi"));

        Assert.Contains("Copilot", report.Refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvalRun_OverTheRunCap_IsRefused()
    {
        var cases = Enumerable.Range(0, 7).Select(i => Case("hi") with { Id = $"c{i}", Repeats = 5 }).ToArray();

        var report = await RunAsync(NewUser(), Agent(), null, cases);

        Assert.Contains("at most", report.Refusal, StringComparison.Ordinal);
    }

    // AC7: the research loop's later iteration replaces the draft, and the assertion sees the final answer only.
    [Fact]
    public async Task EvalRun_ResearchTextReset_AssertsOnFinalAnswer()
    {
        var report = await RunAsync(NewUser(), Agent(kind: AgentKinds.Research), null,
            Case(FakeChatClient.ResearchTrigger, new EvalAssertion("answerMatches", Value: @"^\[loopfeedback:1\]")));

        var c = Assert.Single(report.Cases);
        Assert.Equal(1, c.Passes);
    }

    // A tool the eval removed reads "refused", neither pass nor fail.
    [Fact]
    public async Task EvalRun_AssertionOnAnOwnerScopedTool_IsRefusedNotFailed()
    {
        var report = await RunAsync(NewUser(), Agent(), null, Case("hi", new EvalAssertion("toolCalled", "send_push_notification")));

        var c = Assert.Single(report.Cases);
        Assert.Equal(1, Assert.Single(c.Assertions).Refused);
        Assert.NotEmpty(c.Notes);
        Assert.Equal(0, c.Failures);
    }
}
