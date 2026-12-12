using Agent42.Agents;
using Orleans.Core.Internal;

namespace Agent42.Tests;

/// <summary>
/// The canvas key-hash directory (K1): its own grain type, so a stored-agent key never resolves here and a
/// canvas key never resolves in the stored-agent directory.
/// </summary>
public sealed class CanvasKeyDirectoryGrainTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    [Fact]
    public async Task Register_Resolve_Deregister_RoundTrips()
    {
        var directory = Cluster.GrainFactory.GetGrain<ICanvasKeyDirectoryGrain>(ApiKey.Hash("sk_canvas_dir-roundtrip"));

        Assert.Null(await directory.ResolveAsync());

        await directory.RegisterAsync("user-1", "agent-1");
        Assert.Equal(new CanvasKeyOwner("user-1", "agent-1"), await directory.ResolveAsync());

        await directory.DeregisterAsync();
        Assert.Null(await directory.ResolveAsync());
    }

    [Fact]
    public async Task Registration_SurvivesReactivation()
    {
        var hash = ApiKey.Hash("sk_canvas_dir-persist");
        var directory = Cluster.GrainFactory.GetGrain<ICanvasKeyDirectoryGrain>(hash);
        await directory.RegisterAsync("user-2", "agent-2");

        await directory.AsReference<IGrainManagementExtension>().DeactivateOnIdle();

        Assert.Equal(new CanvasKeyOwner("user-2", "agent-2"), await Cluster.GrainFactory.GetGrain<ICanvasKeyDirectoryGrain>(hash).ResolveAsync());
    }

    // AC4b groundwork: the two credential namespaces never share a directory.
    [Fact]
    public async Task CanvasDirectory_IsSeparateFromTheStoredAgentDirectory()
    {
        var hash = ApiKey.Hash("sk_canvas_dir-namespaces");
        await Cluster.GrainFactory.GetGrain<ICanvasKeyDirectoryGrain>(hash).RegisterAsync("user-3", "agent-3");

        Assert.Null(await Cluster.GrainFactory.GetGrain<IAgentKeyDirectoryGrain>(hash).ResolveAsync());
    }

    [Fact]
    public void CanvasKeys_UseTheirOwnPrefix_AndAgentKeysAreUnchanged()
    {
        var (raw, hash) = ApiKey.Generate(ApiKey.CanvasPrefix);
        Assert.StartsWith("sk_canvas_", raw, StringComparison.Ordinal);
        Assert.Equal(ApiKey.Hash(raw), hash);
        Assert.StartsWith("sk_agent_", ApiKey.Generate().Raw, StringComparison.Ordinal);
    }
}
