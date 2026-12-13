using Orleans.Runtime;

namespace Agent42.Agents;

[GenerateSerializer]
[Alias("Agent42.Agents.UserMapsConfigState")]
public sealed class UserMapsConfigState
{
    // UserMapsConfig.Empty is a factory, so this is a per-state default, never a shared mutable static.
    [Id(0)]
    public UserMapsConfig Config { get; set; } = UserMapsConfig.Empty;
}

/// <summary>
/// Per-user Google Maps key grain (ADR 0167). Rides the shared "agent-state" provider on a distinct "maps" state name (like
/// <see cref="UserWebSearchConfigGrain"/>'s "websearch"), so a user key never lands in the 2 MB session (ADR 0004).
/// </summary>
public sealed class UserMapsConfigGrain(
    [PersistentState("maps", AgentGrain.StorageProviderName)] IPersistentState<UserMapsConfigState> state)
    : Grain, IUserMapsConfigGrain
{
    public Task<UserMapsConfig> GetAsync() => Task.FromResult(state.State.Config);

    public Task<UserMapsConfig> SetKeyAsync(string ciphertext) =>
        string.IsNullOrEmpty(ciphertext) ? GetAsync() : BumpAsync(state.State.Config with { KeyCiphertext = ciphertext });

    public Task<UserMapsConfig> ClearKeyAsync() =>
        state.State.Config.HasKey ? BumpAsync(state.State.Config with { KeyCiphertext = null }) : GetAsync();

    private async Task<UserMapsConfig> BumpAsync(UserMapsConfig next)
    {
        state.State.Config = next with { Version = next.Version + 1 };
        await state.WriteStateAsync();
        return state.State.Config;
    }
}
