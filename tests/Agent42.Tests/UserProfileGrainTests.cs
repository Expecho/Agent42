using Agent42.Agents;
using Orleans.Core.Internal;

namespace Agent42.Tests;

public sealed class UserProfileGrainTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    // AC1: the preferred language persists and survives grain deactivation (Cosmos in prod).
    [Fact]
    public async Task UserProfile_RoundTrips_AndSurvivesReactivation()
    {
        const string user = "profile-roundtrip-user";
        var profile = Cluster.GrainFactory.GetGrain<IUserProfileGrain>(user);

        // Never saved → the empty default.
        Assert.Equal("", (await profile.GetAsync()).PreferredLanguage);

        var saved = await profile.SaveAsync(new UserProfile("nl-NL"));
        Assert.Equal("nl-NL", saved.PreferredLanguage);
        Assert.Equal("nl-NL", (await profile.GetAsync()).PreferredLanguage);

        // Force deactivation so the next call re-reads persisted state.
        await profile.AsReference<IGrainManagementExtension>().DeactivateOnIdle();

        var reactivated = Cluster.GrainFactory.GetGrain<IUserProfileGrain>(user);
        Assert.Equal("nl-NL", (await reactivated.GetAsync()).PreferredLanguage);
    }

    // AC11 (ADR 0021): the user's default selectable-tools set persists and survives reactivation, and
    // language + EnabledTools are independent (saving one preserves the other via the record `with`).
    [Fact]
    public async Task UserProfile_RoundTripsEnabledTools_AndSurvivesReactivation()
    {
        const string user = "profile-tools-user";
        var profile = Cluster.GrainFactory.GetGrain<IUserProfileGrain>(user);

        var saved = await profile.SaveAsync(new UserProfile("de-DE", "system", [ToolCatalog.WebSearch, ToolCatalog.Scheduling]));
        Assert.Equal("de-DE", saved.PreferredLanguage);
        Assert.Equal(new[] { ToolCatalog.WebSearch, ToolCatalog.Scheduling }, saved.EnabledTools);

        await profile.AsReference<IGrainManagementExtension>().DeactivateOnIdle();

        var reactivated = Cluster.GrainFactory.GetGrain<IUserProfileGrain>(user);
        var reread = await reactivated.GetAsync();
        Assert.Equal("de-DE", reread.PreferredLanguage);
        Assert.Equal(new[] { ToolCatalog.WebSearch, ToolCatalog.Scheduling }, reread.EnabledTools);
    }

    [Fact]
    public async Task UserProfile_TrimsAndCapsLanguageTag()
    {
        var profile = Cluster.GrainFactory.GetGrain<IUserProfileGrain>("profile-cap-user");

        var saved = await profile.SaveAsync(new UserProfile("  en-US  "));
        Assert.Equal("en-US", saved.PreferredLanguage);

        var overlong = await profile.SaveAsync(new UserProfile(new string('x', 200)));
        Assert.True(overlong.PreferredLanguage.Length <= 35);
    }

    // Deterministic guard for the "shared static instance must never be a grain-state default"
    // gotcha: UserProfile.Empty must be a factory (fresh instance per access), never a cached
    // singleton — a shared static default is mutated by Orleans' copier and leaks across grains.
    [Fact]
    public void UserProfile_Empty_IsAFreshInstance_NotASharedSingleton()
    {
        Assert.NotSame(UserProfile.Empty, UserProfile.Empty);
    }

    // Theme (ADR 0005 field #2): server-side source of truth. Valid choices round-trip;
    // anything else — including the null a legacy pre-Theme profile deserializes as — clamps
    // to "system", so the client never receives an unrenderable value.
    [Theory]
    [InlineData("light", "light")]
    [InlineData("dark", "dark")]
    [InlineData("system", "system")]
    [InlineData("  LIGHT  ", "light")]   // trimmed + lowercased
    [InlineData("neon", "system")]        // unknown → system
    [InlineData("", "system")]            // blank → system
    public async Task UserProfile_NormalizesTheme(string input, string expected)
    {
        var profile = Cluster.GrainFactory.GetGrain<IUserProfileGrain>($"profile-theme-{expected}-{input.Trim()}");

        var saved = await profile.SaveAsync(new UserProfile("en-US", input));
        Assert.Equal(expected, saved.Theme);
        Assert.Equal(expected, (await profile.GetAsync()).Theme);
    }

    // Palette (ADR 0129, [Id(4)]): a second axis beside Theme. Known ids round-trip; null/blank/unknown clamp to amber.
    [Theory]
    [InlineData("ocean", "ocean")]
    [InlineData("  GRAPHITE ", "graphite")]
    [InlineData("neon", "amber")]
    [InlineData("", "amber")]
    [InlineData(null, "amber")]
    public async Task UserProfile_NormalizesPalette(string? input, string expected)
    {
        var profile = Cluster.GrainFactory.GetGrain<IUserProfileGrain>($"profile-palette-{expected}-{input?.Trim() ?? "null"}");

        var saved = await profile.SaveAsync(new UserProfile("en-US", Palette: input));
        Assert.Equal(expected, saved.Palette);
        Assert.Equal(expected, (await profile.GetAsync()).Palette);
    }

    // Zone tests use real IANA ids. On Linux CI they resolve through tzdata; on a Windows dev host .NET maps
    // IANA ids through ICU, so the same ids work there too.
    [Fact]
    public async Task Profile_TimeZone_RoundTrips()
    {
        var profile = Cluster.GrainFactory.GetGrain<IUserProfileGrain>("profile-tz-roundtrip");
        Assert.Null((await profile.GetAsync()).TimeZone);

        var saved = await profile.SaveAsync(new UserProfile("en-US", TimeZone: "  Europe/Amsterdam "));

        Assert.Equal("Europe/Amsterdam", saved.TimeZone);
        Assert.Equal("Europe/Amsterdam", (await profile.GetAsync()).TimeZone);
    }

    [Theory]
    [InlineData("Not/AZone")]
    [InlineData("")]
    [InlineData(null)]
    public async Task Profile_UnknownZone_KeepsStoredZone(string? bad)
    {
        var profile = Cluster.GrainFactory.GetGrain<IUserProfileGrain>("profile-tz-keep-" + (bad ?? "null") + bad?.Length);
        await profile.SaveAsync(new UserProfile("en-US", TimeZone: "Europe/Amsterdam"));

        var saved = await profile.SaveAsync(new UserProfile("nl-NL", TimeZone: bad));

        Assert.Equal("Europe/Amsterdam", saved.TimeZone);
        Assert.Equal("nl-NL", saved.PreferredLanguage); // the rest of the save still applies
    }

    [Fact]
    public async Task Profile_UnknownZone_WithNothingStored_StaysNull()
    {
        var profile = Cluster.GrainFactory.GetGrain<IUserProfileGrain>("profile-tz-none");
        var saved = await profile.SaveAsync(new UserProfile("en-US", TimeZone: "Nope/Zone"));
        Assert.Null(saved.TimeZone);
    }

    [Fact]
    public void UserProfile_NeverSaved_HasNoPalette()
    {
        Assert.Null(UserProfile.Empty.Palette);
    }

    [Fact]
    public async Task UserProfile_DefaultTheme_IsSystem()
    {
        var profile = Cluster.GrainFactory.GetGrain<IUserProfileGrain>("profile-theme-default");

        // Never saved → empty default carries "system".
        Assert.Equal("system", (await profile.GetAsync()).Theme);

        // Saved without touching theme → still "system".
        var saved = await profile.SaveAsync(new UserProfile("en-US"));
        Assert.Equal("system", saved.Theme);
    }

    // Follow-up suggestions preference: null-sentinel (null = ON default). It round-trips, survives
    // reactivation, and is independent of the other fields (record `with`), like Theme/EnabledTools.
    [Fact]
    public async Task UserProfile_RoundTripsSuggestFollowUps_AndSurvivesReactivation()
    {
        const string user = "profile-suggest-user";
        var profile = Cluster.GrainFactory.GetGrain<IUserProfileGrain>(user);

        // Never saved → null (treated as ON wherever the flag is read).
        Assert.Null((await profile.GetAsync()).SuggestFollowUps);

        var saved = await profile.SaveAsync(
            UserProfile.Empty with { PreferredLanguage = "en-US", SuggestFollowUps = false });
        Assert.False(saved.SuggestFollowUps);
        Assert.Equal("en-US", saved.PreferredLanguage);

        await profile.AsReference<IGrainManagementExtension>().DeactivateOnIdle();

        var reread = await Cluster.GrainFactory.GetGrain<IUserProfileGrain>(user).GetAsync();
        Assert.False(reread.SuggestFollowUps);
    }

    [Fact]
    public async Task UserProfile_DefaultSuggestFollowUps_IsNull_MeaningOn()
    {
        var profile = Cluster.GrainFactory.GetGrain<IUserProfileGrain>("profile-suggest-default");

        // Never saved → empty default carries null (ON). Saving without touching it preserves null.
        Assert.Null((await profile.GetAsync()).SuggestFollowUps);
        var saved = await profile.SaveAsync(new UserProfile("en-US"));
        Assert.Null(saved.SuggestFollowUps);
    }

    [Fact]
    public async Task UserProfile_IsIsolatedPerUser()
    {
        var alice = Cluster.GrainFactory.GetGrain<IUserProfileGrain>("profile-alice");
        var bob = Cluster.GrainFactory.GetGrain<IUserProfileGrain>("profile-bob");

        await alice.SaveAsync(new UserProfile("fr-FR"));

        Assert.Equal("fr-FR", (await alice.GetAsync()).PreferredLanguage);
        Assert.Equal("", (await bob.GetAsync()).PreferredLanguage);
    }
}
