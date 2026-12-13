using Agent42.Agents;
using Orleans.Core.Internal;

namespace Agent42.Tests;

/// <summary>
/// The canvas share directory (its own grain type, ADR 0166 MR-D) and the per-user links grain that keeps it in sync. The
/// load-bearing properties: a token resolves only in ITS namespace, revoke and rotate kill the directory entry, and the
/// html/image switch is false unless set.
/// </summary>
public sealed class CanvasShareDirectoryGrainTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private ICanvasShareDirectoryGrain Directory(string token) => Cluster.GrainFactory.GetGrain<ICanvasShareDirectoryGrain>(ShareToken.Hash(token));

    private IUserCanvasSharesGrain Shares(string user) => Cluster.GrainFactory.GetGrain<IUserCanvasSharesGrain>(user);

    [Fact]
    public async Task Register_Resolve_Deregister_RoundTrips_AndTheSwitchDefaultsOff()
    {
        var directory = Directory("shr_canvas-dir-roundtrip");
        Assert.Null(await directory.ResolveAsync());

        await directory.RegisterAsync("u1", "c1", includeHtmlAndImages: false);
        Assert.Equal(new CanvasShareTarget("u1", "c1", false), await directory.ResolveAsync());

        await directory.RegisterAsync("u1", "c1", includeHtmlAndImages: true);
        Assert.Equal(new CanvasShareTarget("u1", "c1", true), await directory.ResolveAsync());

        await directory.DeregisterAsync();
        Assert.Null(await directory.ResolveAsync());
    }

    [Fact]
    public async Task Registration_SurvivesReactivation()
    {
        var directory = Directory("shr_canvas-dir-persist");
        await directory.RegisterAsync("u2", "c2", includeHtmlAndImages: true);

        await directory.AsReference<IGrainManagementExtension>().DeactivateOnIdle();

        Assert.Equal(new CanvasShareTarget("u2", "c2", true), await Directory("shr_canvas-dir-persist").ResolveAsync());
    }

    [Fact]
    public async Task CanvasDirectory_IsSeparateFromTheConversationAndFleetDirectories()
    {
        const string Token = "shr_canvas-dir-namespaces";
        await Directory(Token).RegisterAsync("u3", "c3", false);

        var hash = ShareToken.Hash(Token);
        Assert.Null(await Cluster.GrainFactory.GetGrain<IShareLinkDirectoryGrain>(hash).ResolveAsync());
        Assert.Null(await Cluster.GrainFactory.GetGrain<IFleetShareLinkDirectoryGrain>(hash).ResolveAsync());
    }

    [Fact]
    public async Task Enable_MintsOneStableToken_AndRegistersIt()
    {
        var first = await Shares("share-user-1").EnableAsync("c1", includeHtmlAndImages: false);
        var again = await Shares("share-user-1").EnableAsync("c1", includeHtmlAndImages: false);

        Assert.StartsWith("shr_", first.Token, StringComparison.Ordinal);
        Assert.Equal(first.Token, again.Token);
        Assert.False(first.IncludeHtmlAndImages);
        Assert.Equal(new CanvasShareTarget("share-user-1", "c1", false), await Directory(first.Token).ResolveAsync());
    }

    [Fact]
    public async Task Enable_OnAnExistingLink_ChangesTheSwitchInBothPlaces_AndKeepsTheToken()
    {
        var user = "share-user-2";
        var link = await Shares(user).EnableAsync("c1", false);

        var widened = await Shares(user).EnableAsync("c1", true);
        Assert.Equal(link.Token, widened.Token);
        Assert.True((await Shares(user).GetAsync("c1"))!.IncludeHtmlAndImages);
        Assert.True((await Directory(link.Token).ResolveAsync())!.IncludeHtmlAndImages);

        await Shares(user).EnableAsync("c1", false);
        Assert.False((await Directory(link.Token).ResolveAsync())!.IncludeHtmlAndImages);
    }

    [Fact]
    public async Task Rotate_KillsTheOldToken_AndKeepsTheSwitch()
    {
        var user = "share-user-3";
        var old = await Shares(user).EnableAsync("c1", true);

        var rotated = await Shares(user).RotateAsync("c1");

        Assert.NotNull(rotated);
        Assert.NotEqual(old.Token, rotated.Token);
        Assert.Null(await Directory(old.Token).ResolveAsync());
        Assert.Equal(new CanvasShareTarget(user, "c1", true), await Directory(rotated.Token).ResolveAsync());
        Assert.Null(await Shares(user).RotateAsync("never-shared"));
    }

    // Revoke deregisters the directory FIRST (gotchas: share link), and leaves no residue in either place.
    [Fact]
    public async Task Remove_DeregistersTheDirectory_AndForgetsTheLink()
    {
        var user = "share-user-4";
        var link = await Shares(user).EnableAsync("c1", false);
        var other = await Shares(user).EnableAsync("c2", false);

        await Shares(user).RemoveAsync("c1");
        await Shares(user).RemoveAsync("c1");   // idempotent

        Assert.Null(await Directory(link.Token).ResolveAsync());
        Assert.Null(await Shares(user).GetAsync("c1"));
        Assert.NotNull(await Directory(other.Token).ResolveAsync());   // another canvas of the same user is untouched
    }

    [Fact]
    public async Task Links_SurviveReactivation_WithTheirRawToken()
    {
        var user = "share-user-5";
        var link = await Shares(user).EnableAsync("c1", true);

        await Shares(user).AsReference<IGrainManagementExtension>().DeactivateOnIdle();

        var restored = await Shares(user).GetAsync("c1");
        Assert.Equal((link.Token, true), (restored!.Token, restored.IncludeHtmlAndImages));
    }
}
