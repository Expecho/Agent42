using Agent42.Agents;
using Orleans.Core.Internal;

namespace Agent42.Tests;

public sealed class UserAppsGrainTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private static AppVersion Version(string code = "Console.WriteLine(1);") =>
        new() { Code = code, Description = "Prints a number", SecretNames = ["API_KEY"] };

    private IUserAppsGrain Apps() => Cluster.GrainFactory.GetGrain<IUserAppsGrain>($"apps-{Guid.NewGuid():N}");

    [Fact]
    public async Task A_stale_hash_is_refused_and_the_old_version_keeps_running_while_an_edit_waits()
    {
        var apps = Apps();
        var first = Version();
        Assert.Null(await apps.SaveDraftAsync("rates", first));
        Assert.Equal(AppDecisionResult.Done, await apps.ApproveAsync("rates", first.Hash));

        var edit = Version("Console.WriteLine(2);");
        Assert.Null(await apps.SaveDraftAsync("rates", edit));

        Assert.Equal(AppDecisionResult.Stale, await apps.ApproveAsync("rates", first.Hash));
        var app = await apps.GetAppAsync("rates");
        Assert.Equal(first.Hash, app!.Approved!.Hash);
        Assert.Equal(edit.Hash, app.Pending!.Hash);
    }

    [Fact]
    public async Task The_revision_moves_on_approve_and_delete_and_state_survives_reactivation()
    {
        var apps = Apps();
        var version = Version();
        await apps.SaveDraftAsync("rates", version);
        Assert.Equal(0, (await apps.GetAsync()).Revision);
        await apps.ApproveAsync("rates", version.Hash);
        await apps.SetSecretAsync("API_KEY", "cipher");

        await apps.AsReference<IGrainManagementExtension>().DeactivateOnIdle();

        var snapshot = await apps.GetAsync();
        Assert.Equal(1, snapshot.Revision);
        Assert.Equal(["API_KEY"], snapshot.SecretNames);
        Assert.Equal("cipher", (await apps.GetSecretCiphertextsAsync(["API_KEY", "OTHER"]))["API_KEY"]);
        Assert.True(await apps.DeleteAsync("rates"));
        Assert.Equal(2, (await apps.GetAsync()).Revision);
    }

    [Fact]
    public async Task Rejecting_a_new_app_removes_it_and_rejecting_an_edit_keeps_the_approved_version()
    {
        var apps = Apps();
        var first = Version();
        await apps.SaveDraftAsync("rates", first);
        await apps.RejectAsync("rates", first.Hash);
        Assert.Null(await apps.GetAppAsync("rates"));

        await apps.SaveDraftAsync("rates", first);
        await apps.ApproveAsync("rates", first.Hash);
        var edit = Version("Console.WriteLine(2);");
        await apps.SaveDraftAsync("rates", edit);
        await apps.RejectAsync("rates", edit.Hash);

        var app = await apps.GetAppAsync("rates");
        Assert.Null(app!.Pending);
        Assert.Equal(first.Hash, app.Approved!.Hash);
    }

    [Theory]
    [InlineData("Rates")]
    [InlineData("1rates")]
    [InlineData("rates-x")]
    [InlineData("rates\n")]
    public async Task A_bad_app_name_is_refused(string name) =>
        Assert.NotNull(await Apps().SaveDraftAsync(name, Version()));

    [Theory]
    [InlineData("PATH")]
    [InlineData("DOTNET_X")]
    [InlineData("lower")]
    public async Task A_bad_secret_name_is_refused(string name) =>
        Assert.NotNull(await Apps().SetSecretAsync(name, "cipher"));

    [Fact]
    public async Task The_app_limit_holds_for_drafts_and_build_errors()
    {
        var apps = Apps();
        for (var i = 0; i < AppLimits.MaxApps; i++)
        {
            Assert.Null(await apps.SaveDraftAsync($"app{i}", Version()));
        }

        Assert.NotNull(await apps.SaveDraftAsync("onemore", Version()));
        await apps.RecordBuildErrorAsync("onemore", "boom");

        Assert.Equal(AppLimits.MaxApps, (await apps.GetAsync()).Apps.Count);
        Assert.Null(await apps.SaveDraftAsync("app0", Version("Console.WriteLine(3);")));
    }
}
