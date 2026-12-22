using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Orleans;
using Orleans.Runtime;
using Orleans.Storage;

namespace Agent42.Tests;

/// <summary>A grain with no state: which silo and which activation answered.</summary>
public interface IClusterProbeGrain : IGrainWithStringKey
{
    Task<(string Silo, Guid Activation)> WhoAsync();
}

public sealed class ClusterProbeGrain(Orleans.Runtime.ILocalSiloDetails silo) : Grain, IClusterProbeGrain
{
    private readonly Guid _activation = Guid.NewGuid();

    public Task<(string Silo, Guid Activation)> WhoAsync() => Task.FromResult((silo.Name, _activation));
}

/// <summary>
/// ADR 0174 over a real Postgres (Testcontainers; skips without Docker): the membership script, two silos forming one cluster,
/// a restart over a stale row, and the <c>ServiceId</c> pin keeping stored state visible. Spike S4 measured the same behaviour on
/// processes that were hard-killed; these tests cover what can run in one process.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class PostgresClusteringTests(PostgresFixture postgres)
{
    private static int ActiveMembers(IHost host) =>
        host.Services.GetRequiredService<IClusterMembershipService>().CurrentSnapshot.Members.Values
            .Count(m => m.Status == SiloStatus.Active);

    private static async Task<string> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToString(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    [DockerFact]
    public async Task PostgresSchema_Membership_AppliedOnce()
    {
        var cs = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(cs);

        await PostgresSchema.EnsureAsync(dataSource);
        await PostgresSchema.EnsureAsync(dataSource); // a second start must not fail on the non-idempotent Orleans script

        Assert.Equal("True", await ScalarAsync(cs, "SELECT to_regclass('orleansmembershiptable') IS NOT NULL"));
        Assert.Equal("True", await ScalarAsync(cs, "SELECT to_regclass('orleansmembershipversiontable') IS NOT NULL"));
    }

    [DockerFact]
    public async Task PostgresTwoSilos_FormOneCluster()
    {
        var cs = await postgres.CreateDatabaseAsync();
        using var a = await PostgresSilo.StartClusteredAsync(cs, "silo-a");
        using var b = await PostgresSilo.StartClusteredAsync(cs, "silo-b");

        await TestWait.WaitUntilAsync(() => ActiveMembers(a) == 2 && ActiveMembers(b) == 2, "both silos to see two active members", TimeSpan.FromSeconds(30));
        var names = a.Services.GetRequiredService<IClusterMembershipService>().CurrentSnapshot.Members.Values.Select(m => m.Name).Order();
        Assert.Equal(["silo-a", "silo-b"], names); // SiloName reaches the membership table, which is what maps "silo X is Dead" to a replica
    }

    [DockerFact]
    public async Task Grain_SingleActivation_AcrossTwoSilos()
    {
        var cs = await postgres.CreateDatabaseAsync();
        using var a = await PostgresSilo.StartClusteredAsync(cs, "silo-a");
        using var b = await PostgresSilo.StartClusteredAsync(cs, "silo-b");
        await TestWait.WaitUntilAsync(() => ActiveMembers(a) == 2 && ActiveMembers(b) == 2, "the cluster to form", TimeSpan.FromSeconds(30));

        var viaA = await a.Services.GetRequiredService<IGrainFactory>().GetGrain<IClusterProbeGrain>("one").WhoAsync();
        var viaB = await b.Services.GetRequiredService<IGrainFactory>().GetGrain<IClusterProbeGrain>("one").WhoAsync();

        Assert.Equal(viaA, viaB); // the same silo AND the same activation: it is one cluster, not two one-silo clusters
    }

    [DockerFact]
    public async Task PostgresSilo_RestartOverStaleRow_Recovers()
    {
        var cs = await postgres.CreateDatabaseAsync();
        var (siloPort, gatewayPort) = (PostgresSilo.FreePort(), PostgresSilo.FreePort());
        using (await PostgresSilo.StartClusteredAsync(cs, "before-crash", siloPort, gatewayPort))
        {
        }

        // A crash leaves the row Active (a graceful stop marks it Dead): put it back.
        await ScalarAsync(cs, "UPDATE orleansmembershiptable SET status = 3");

        using var restarted = await PostgresSilo.StartClusteredAsync(cs, "after-crash", siloPort, gatewayPort);

        await TestWait.WaitUntilAsync(() => ActiveMembers(restarted) == 1, "the restarted silo to be the only active member", TimeSpan.FromSeconds(30));
        Assert.Equal("1", await ScalarAsync(cs, "SELECT count(*) FROM orleansmembershiptable WHERE status = 3"));
    }

    [DockerFact]
    public async Task Postgres_RoundTrip_VisibleAcrossClusteringSwitch()
    {
        // State written under the old localhost clustering must read under the new membership: ServiceId is a data key.
        var cs = await postgres.CreateDatabaseAsync();
        var grainId = GrainId.Create("test", "user-1/conv-1");
        using (var old = await PostgresSilo.StartAsync(cs))
        {
            var storage = old.Services.GetRequiredKeyedService<IGrainStorage>(AgentGrain.StorageProviderName);
            await storage.WriteStateAsync("state", grainId, new GrainState<AgentGrainState> { State = GoldenStates.AgentGrain() });
        }

        using var clustered = await PostgresSilo.StartClusteredAsync(cs, "silo-a");
        var read = new GrainState<AgentGrainState> { State = new AgentGrainState() };
        await clustered.Services.GetRequiredKeyedService<IGrainStorage>(AgentGrain.StorageProviderName).ReadStateAsync("state", grainId, read);

        Assert.Equivalent(GoldenStates.AgentGrain(), read.State, strict: true);
    }
}
