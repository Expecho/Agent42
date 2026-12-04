using Orleans.Runtime;

namespace Agent42.Agents;

[GenerateSerializer]
[Alias("Agent42.Agents.UserProfileState")]
public sealed class UserProfileState
{
    // UserProfile.Empty is a factory (returns a fresh instance), so this is a per-state
    // default, never a shared mutable static — see the note on UserProfile.Empty.
    [Id(0)]
    public UserProfile Profile { get; set; } = UserProfile.Empty;
}

/// <summary>
/// Per-user profile grain. Rides the shared "agent-state" storage provider (Orleans
/// partitions by grain type, so no dedicated Cosmos container is needed — see ADR 0001
/// and the pre-declared-containers gotcha). Uses a distinct "profile" state name,
/// alongside the registry's "agents" and the index's "conversations".
/// </summary>
public sealed class UserProfileGrain : Grain, IUserProfileGrain
{
    // BCP-47 tags are short; the curated dropdown is the real gate, this is defense-in-depth.
    private const int MaxLanguageTagLength = 35;

    // The only valid theme choices; anything else (including legacy null) clamps to "system".
    private static readonly string[] ValidThemes = ["system", "light", "dark"];

    private readonly IPersistentState<UserProfileState> _state;

    public UserProfileGrain(
        [PersistentState("profile", AgentGrain.StorageProviderName)] IPersistentState<UserProfileState> state)
    {
        _state = state;
    }

    public Task<UserProfile> GetAsync() => Task.FromResult(_state.State.Profile);

    public async Task<UserProfile> SaveAsync(UserProfile profile)
    {
        var language = (profile.PreferredLanguage ?? "").Trim();
        if (language.Length > MaxLanguageTagLength)
        {
            language = language[..MaxLanguageTagLength];
        }

        var theme = (profile.Theme ?? "").Trim().ToLowerInvariant();
        if (!ValidThemes.Contains(theme))
        {
            theme = "system";
        }

        // An unknown or blank zone keeps the stored one (the endpoint does `current with {...}`, so storing null
        // here would let a bad client value erase a good zone). The rest of the save still applies.
        var zone = IsKnownTimeZone(profile.TimeZone) ? profile.TimeZone!.Trim() : _state.State.Profile.TimeZone;

        var stored = profile with { PreferredLanguage = language, Theme = theme, Palette = ThemePalettes.Normalize(profile.Palette), TimeZone = zone };
        _state.State.Profile = stored;
        await _state.WriteStateAsync();
        return stored;
    }

    private static bool IsKnownTimeZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 64)
        {
            return false;
        }

        try
        {
            TimeZoneInfo.FindSystemTimeZoneById(id.Trim());
            return true;
        }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return false;
        }
    }
}
