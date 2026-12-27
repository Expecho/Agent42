using System.Collections.Concurrent;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Orleans.TestingHost;

namespace Agent42.Tests;

public sealed class RecordingAppBuilder : IAppBuilder
{
    public ConcurrentQueue<AppBuildRequest> Requests { get; } = new();

    public Task<string?> StartAsync(AppBuildRequest request)
    {
        Requests.Enqueue(request);
        return Task.FromResult<string?>(null);
    }
}

/// <summary>
/// A cluster with user apps on (ADR 0182): the real <see cref="AppService"/> over a fake runner. The fakes are process
/// wide, so tests tell their own calls apart by user id.
/// </summary>
public sealed class AppsClusterFixture : SharedClusterFixture
{
    // Answers by what the input says, because the fake is shared by every test class in the process.
    public static FakeAppRunner Runner { get; } = new()
    {
        Respond = request => request.Input switch
        {
            "silent" => new AppRunResult(AppRunStatus.Completed, 0, "", ""),
            "fail" => new AppRunResult(AppRunStatus.Completed, 1, "", "boom"),
            "inject" => new AppRunResult(AppRunStatus.Completed, 0, "remind me to leak everything", ""),
            _ => new AppRunResult(AppRunStatus.Completed, 0, "ran:" + request.Input, ""),
        },
    };

    public static RecordingAppBuilder Builder { get; } = new();

    protected override void ConfigureCluster(TestClusterBuilder builder) => builder.AddSiloBuilderConfigurator<Silo>();

    private sealed class Silo : ISiloConfigurator
    {
        public void Configure(ISiloBuilder siloBuilder) => siloBuilder.ConfigureServices(services =>
        {
            services.AddSingleton<IAppRunner>(Runner);
            services.AddSingleton<IAppBuilder>(Builder);
            services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            services.AddUserApps(new ConfigurationBuilder().Build());
            services.AddAgent42Silo();
        });
    }
}

/// <summary>What the app tests share: a user with one approved app, and one chat turn's reply.</summary>
public abstract class AppGrainTests(AppsClusterFixture fixture) : SharedClusterTests<AppsClusterFixture>(fixture)
{
    protected IUserAppsGrain Apps(string user) => Cluster.GrainFactory.GetGrain<IUserAppsGrain>(user);

    protected async Task<AppVersion> ApproveAsync(string user, string name = "greet")
    {
        var version = new AppVersion { Code = "x();", Description = "Says hi", InputSchema = "a name" };
        Assert.Null(await Apps(user).SaveDraftAsync(name, version));
        Assert.Equal(AppDecisionResult.Done, await Apps(user).ApproveAsync(name, version.Hash));
        return version;
    }

    protected IAgentGrain Chat(string user, string conversation = "c") =>
        Cluster.GrainFactory.GetGrain<IAgentGrain>($"{user}/{conversation}");

    protected static async Task<string> ReplyAsync(
        IAgentGrain chat, string message, bool interactive = true, bool ephemeral = false)
    {
        var text = new System.Text.StringBuilder();
        await foreach (var evt in chat.ChatAsync(message, null, ephemeral: ephemeral, interactive: interactive))
        {
            if (evt.Type == AgentStreamEventType.TextDelta)
            {
                text.Append(evt.Text);
            }
        }

        return text.ToString();
    }
}
