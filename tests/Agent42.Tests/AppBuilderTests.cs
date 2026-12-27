using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agent42.Tests;

/// <summary>Writes the files a Copilot session would, without a model.</summary>
public sealed class FakeAppBuildSession : IAppBuildSession
{
    public Func<string, Task> Write { get; set; } = root => WriteFilesAsync(root, "Console.WriteLine();");
    public string? Refuse { get; set; }
    public List<AppBuildSessionRequest> Requests { get; } = [];

    public static async Task WriteFilesAsync(string root, string code)
    {
        await File.WriteAllTextAsync(Path.Combine(root, "app.cs"), code);
        await File.WriteAllTextAsync(Path.Combine(root, "tests", "tests.cs"), "// tests");
        await File.WriteAllTextAsync(
            Path.Combine(root, "manifest.json"), """{"description":"Says hi","input":"a name","secretNames":["API_KEY"]}""");
    }

    public string? Refusal(IChatClientFactory factory, string model) => Refuse;

    public Task RunAsync(AppBuildSessionRequest request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        return Write(request.Workspace);
    }
}

public sealed class AppBuilderTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private readonly FakeAppBuildSession _session = new();
    private readonly FakeAppRunner _runner = new();

    private AppBuilderService Builder(TimeSpan? timeout = null)
    {
        var services = new ServiceCollection().AddSingleton<IAppBuildSession>(_session).BuildServiceProvider();
        var options = new AppBuilderOptions { Timeout = timeout ?? TimeSpan.FromMinutes(1) };
        return new AppBuilderService(Cluster.GrainFactory, _runner, services, options, NullLogger<AppBuilderService>.Instance);
    }

    private static AppBuildRequest Request(string user, string name = "greet") =>
        new(user, "c1", name, "Greet the person named on stdin.", "model", new SingleChatClientFactory(new FakeChatClient()));

    private Task<UserApp?> AppAsync(string user) => Cluster.GrainFactory.GetGrain<IUserAppsGrain>(user).GetAppAsync("greet");

    [Fact]
    public async Task A_draft_is_stored_after_the_hosts_own_test_run_with_fake_secrets_only()
    {
        var builder = Builder();

        Assert.Null(await builder.StartAsync(Request("builder-ok")));
        await builder.LastBuild;

        var pending = (await AppAsync("builder-ok"))!.Pending!;
        Assert.Equal("Says hi", pending.Description);
        Assert.Equal(["API_KEY"], pending.SecretNames);
        Assert.Equal("Total: 1", pending.TestOutput);
        Assert.Equal("fake-api_key-value", Assert.Single(_runner.TestSecrets)["API_KEY"]);
    }

    [Fact]
    public async Task No_draft_is_stored_when_the_hosts_test_run_fails()
    {
        _runner.RespondToTests = (_, _) => new AppRunResult(AppRunStatus.Completed, 1, "Total: 1, Failed: 1", "boom");
        var builder = Builder();

        await builder.StartAsync(Request("builder-red"));
        await builder.LastBuild;

        var app = (await AppAsync("builder-red"))!;
        Assert.Null(app.Pending);
        Assert.Contains("boom", app.BuildError);
    }

    [Fact]
    public async Task A_disallowed_directive_is_never_stored_or_tested()
    {
        _session.Write = root => FakeAppBuildSession.WriteFilesAsync(root, "#:property A=b\nx();");
        var builder = Builder();

        await builder.StartAsync(Request("builder-directive"));
        await builder.LastBuild;

        Assert.Null((await AppAsync("builder-directive"))!.Pending);
        Assert.Empty(_runner.TestSecrets);
    }

    [Fact]
    public async Task An_edit_starts_from_the_current_code()
    {
        var builder = Builder();
        await builder.StartAsync(Request("builder-edit"));
        await builder.LastBuild;
        string? seen = null;
        _session.Write = async root =>
        {
            seen = await File.ReadAllTextAsync(Path.Combine(root, "app.cs"));
            await FakeAppBuildSession.WriteFilesAsync(root, "Console.WriteLine(2);");
        };

        await builder.StartAsync(Request("builder-edit"));
        await builder.LastBuild;

        Assert.Equal("Console.WriteLine();", seen);
        Assert.Equal("Console.WriteLine(2);", (await AppAsync("builder-edit"))!.Pending!.Code);
    }

    [Fact]
    public async Task One_build_at_a_time_and_a_slow_one_is_recorded_as_failed()
    {
        var release = new TaskCompletionSource();
        _session.Write = async _ => await release.Task;
        var builder = Builder();

        Assert.Null(await builder.StartAsync(Request("builder-slow")));
        Assert.NotNull(await builder.StartAsync(Request("builder-slow")));
        release.SetResult();
        await builder.LastBuild;

        Assert.NotNull((await AppAsync("builder-slow"))!.BuildError);
    }

    [Fact]
    public async Task An_unusable_model_refuses_before_anything_runs()
    {
        _session.Refuse = "no provider";

        Assert.Equal("no provider", await Builder().StartAsync(Request("builder-refused")));
        Assert.Empty(_session.Requests);
    }

    [Fact]
    public async Task The_real_runner_runs_the_tests_and_requires_at_least_one()
    {
        using var runner = new DotnetAppRunner(new AppRunnerOptions { BuildTimeout = TimeSpan.FromMinutes(3) });
        const string code = """
            Console.WriteLine(Calc.Double(int.Parse(Console.In.ReadToEnd())));
            public static class Calc { public static int Double(int n) => n * 2; }
            """;
        var secrets = new Dictionary<string, string>();

        var passed = await runner.TestAsync(
            code, "using Xunit; public class T { [Fact] public void D() => Assert.Equal(4, Calc.Double(2)); }", secrets);
        var empty = await runner.TestAsync(code, "public class T { }", secrets);

        Assert.True(passed.Succeeded, passed.Error + passed.Output);
        Assert.False(empty.Succeeded);
    }
}
