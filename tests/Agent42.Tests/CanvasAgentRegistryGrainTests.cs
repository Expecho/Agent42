using Agent42.Agents;
using Orleans.Core.Internal;

namespace Agent42.Tests;

/// <summary>
/// Canvas agent registry (K1, AC4, AC12): mint/regenerate/delete keep the key directory in sync, so a revoked or
/// regenerated-away key stops resolving. The crash ORDER itself is pinned by its observable end states: after a
/// regenerate the old hash is dead and the new one live, after a delete the registry and the directory agree.
/// </summary>
public sealed class CanvasAgentRegistryGrainTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private ICanvasAgentRegistryGrain Registry(string user) => Cluster.GrainFactory.GetGrain<ICanvasAgentRegistryGrain>(user);

    private Task<CanvasKeyOwner?> Resolve(string rawKey)
        => Cluster.GrainFactory.GetGrain<ICanvasKeyDirectoryGrain>(ApiKey.Hash(rawKey)).ResolveAsync();

    private static CanvasAgentSpec Spec(string name = "Scout", bool all = true, bool create = false, params string[] canvases)
        => new() { Name = name, AllCanvases = all, CanCreate = create, CanvasIds = [.. canvases] };

    [Fact]
    public async Task Mint_ReturnsRawKeyOnce_StoresOnlyTheHash_AndRegistersIt()
    {
        var registry = Registry("canvas-reg-mint");

        var result = await registry.MintAsync(Spec("  Scout  "));

        Assert.Null(result.Error);
        Assert.StartsWith("sk_canvas_", result.RawKey, StringComparison.Ordinal);
        var agent = result.Agent!;
        Assert.Equal("Scout", agent.Name);
        Assert.Equal(ApiKey.Hash(result.RawKey!), agent.KeyHash);
        Assert.NotEqual(result.RawKey, agent.KeyHash);
        Assert.Equal(new CanvasKeyOwner("canvas-reg-mint", agent.Id), await Resolve(result.RawKey!));

        var listed = Assert.Single(await registry.ListAsync());
        Assert.Equal(agent.Id, listed.Id);
        Assert.Equal(agent.Id, (await registry.GetAsync(agent.Id))!.Id);
    }

    [Fact]
    public async Task Regenerate_KillsTheOldKey_AndTheNewOneResolves()
    {
        var registry = Registry("canvas-reg-regen");
        var minted = await registry.MintAsync(Spec());

        var regenerated = await registry.RegenerateKeyAsync(minted.Agent!.Id);

        Assert.NotEqual(minted.RawKey, regenerated.RawKey);
        Assert.Null(await Resolve(minted.RawKey!));
        Assert.Equal(new CanvasKeyOwner("canvas-reg-regen", minted.Agent.Id), await Resolve(regenerated.RawKey!));
        Assert.Equal(ApiKey.Hash(regenerated.RawKey!), (await registry.GetAsync(minted.Agent.Id))!.KeyHash);
    }

    [Fact]
    public async Task Delete_RevokesTheKey_AndRemovesTheAgent()
    {
        var registry = Registry("canvas-reg-delete");
        var minted = await registry.MintAsync(Spec());

        await registry.DeleteAsync(minted.Agent!.Id);

        Assert.Null(await Resolve(minted.RawKey!));
        Assert.Null(await registry.GetAsync(minted.Agent.Id));
        Assert.Empty(await registry.ListAsync());

        // Idempotent.
        await registry.DeleteAsync(minted.Agent.Id);
    }

    [Fact]
    public async Task Update_ChangesAccess_ButNeverTheKey()
    {
        var registry = Registry("canvas-reg-update");
        var minted = await registry.MintAsync(Spec(all: true));

        var updated = await registry.UpdateAsync(minted.Agent!.Id, Spec("Renamed", all: false, create: true, "c1", " c2 ", "c1", ""));

        Assert.Null(updated.RawKey);
        Assert.Equal("Renamed", updated.Agent!.Name);
        Assert.False(updated.Agent.AllCanvases);
        Assert.True(updated.Agent.CanCreate);
        Assert.Equal(["c1", "c2"], updated.Agent.CanvasIds);
        Assert.True(updated.Agent.CanAccess("c2"));
        Assert.False(updated.Agent.CanAccess("c3"));
        Assert.Equal(minted.Agent.KeyHash, updated.Agent.KeyHash);
        Assert.NotNull(await Resolve(minted.RawKey!));

        // Back to "all": the id list is cleared.
        var all = await registry.UpdateAsync(minted.Agent.Id, Spec(all: true, canvases: "c1"));
        Assert.Empty(all.Agent!.CanvasIds);
        Assert.True(all.Agent.CanAccess("anything"));
    }

    [Fact]
    public async Task Mint_RefusesPastTheCap_AndBadNames_WithoutRegisteringAKey()
    {
        var registry = Registry("canvas-reg-cap");
        for (var i = 0; i < CanvasLimits.MaxAgentsPerUser; i++)
        {
            Assert.Null((await registry.MintAsync(Spec($"a{i}"))).Error);
        }

        var over = await registry.MintAsync(Spec("one too many"));
        Assert.NotNull(over.Error);
        Assert.Null(over.RawKey);
        Assert.Equal(CanvasLimits.MaxAgentsPerUser, (await registry.ListAsync()).Count);

        Assert.NotNull((await Registry("canvas-reg-name").MintAsync(Spec("   "))).Error);
        Assert.NotNull((await Registry("canvas-reg-name").MintAsync(Spec(new string('x', CanvasAgentRegistryGrain.MaxNameLength + 1)))).Error);
    }

    [Fact]
    public async Task UnknownAgent_IsRefusedOrIgnored()
    {
        var registry = Registry("canvas-reg-unknown");

        Assert.NotNull((await registry.UpdateAsync("nope", Spec())).Error);
        Assert.NotNull((await registry.RegenerateKeyAsync("nope")).Error);
        Assert.Null(await registry.GetAsync("nope"));
    }

    [Fact]
    public async Task Agents_AreIsolatedPerUser_AndSurviveReactivation()
    {
        var minted = await Registry("canvas-reg-iso-a").MintAsync(Spec());
        Assert.Empty(await Registry("canvas-reg-iso-b").ListAsync());

        await Registry("canvas-reg-iso-a").AsReference<IGrainManagementExtension>().DeactivateOnIdle();

        var again = await Registry("canvas-reg-iso-a").GetAsync(minted.Agent!.Id);
        Assert.Equal(minted.Agent.KeyHash, again!.KeyHash);
        Assert.Equal(minted.Agent.Created, again.Created);
    }
}
