using Agent42.Agents;
using Orleans.Core.Internal;

namespace Agent42.Tests;

public sealed class UserMapsConfigGrainTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private IUserMapsConfigGrain Grain(string user) => Cluster.GrainFactory.GetGrain<IUserMapsConfigGrain>(user);

    [Fact]
    public async Task Key_RoundTrips_AndSurvivesReactivation()
    {
        const string user = "maps-roundtrip-user";
        var empty = await Grain(user).GetAsync();
        Assert.False(empty.HasKey);
        Assert.Equal(0, empty.Version);

        await Grain(user).SetKeyAsync("cipher");
        await Grain(user).AsReference<IGrainManagementExtension>().DeactivateOnIdle();

        var stored = await Grain(user).GetAsync();
        Assert.Equal("cipher", stored.KeyCiphertext);
        Assert.True(stored.HasKey);
        Assert.Equal(1, stored.Version);
    }

    [Fact]
    public async Task BlankKey_KeepsTheStoredKey_AndClearingAnAbsentKeyDoesNotBump()
    {
        var grain = Grain("maps-blank-user");
        Assert.Equal(0, (await grain.ClearKeyAsync()).Version);

        await grain.SetKeyAsync("secret");
        var kept = await grain.SetKeyAsync("");
        Assert.Equal("secret", kept.KeyCiphertext);
        Assert.Equal(1, kept.Version);

        var cleared = await grain.ClearKeyAsync();
        Assert.False(cleared.HasKey);
        Assert.Equal(2, cleared.Version);
    }

    [Fact]
    public async Task Users_AreIsolated()
    {
        await Grain("maps-iso-a").SetKeyAsync("a-cipher");

        Assert.False((await Grain("maps-iso-b").GetAsync()).HasKey);
    }
}
