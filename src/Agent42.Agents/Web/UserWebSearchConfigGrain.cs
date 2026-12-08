using Orleans.Runtime;

namespace Agent42.Agents;

[GenerateSerializer]
[Alias("Agent42.Agents.UserWebSearchConfigState")]
public sealed class UserWebSearchConfigState
{
    // UserWebSearchConfig.Empty is a factory, so this is a per-state default, never a shared mutable static.
    [Id(0)]
    public UserWebSearchConfig Config { get; set; } = UserWebSearchConfig.Empty;
}

/// <summary>
/// Per-user web-search settings grain (ADR 0157). Rides the shared "agent-state" provider on a distinct "websearch" state
/// name (like <see cref="UserProviderConfigGrain"/>'s "providers"), so a user key never lands in the 2 MB session (ADR 0004).
/// </summary>
public sealed class UserWebSearchConfigGrain(
    [PersistentState("websearch", AgentGrain.StorageProviderName)] IPersistentState<UserWebSearchConfigState> state)
    : Grain, IUserWebSearchConfigGrain
{
    public Task<UserWebSearchConfig> GetAsync() => Task.FromResult(state.State.Config);

    public Task<int> GetVersionAsync() => Task.FromResult(state.State.Config.Version);

    public Task<UserWebSearchConfig> SaveSettingsAsync(IReadOnlyList<WebSearchOrderEntry> order, bool hostedClaude, bool anyPublicUrl) =>
        BumpAsync(state.State.Config with
        {
            // A real List, never a collection expression: this is grain state (gotcha "A collection expression into
            // IReadOnlyList<T> written from INSIDE a grain is unreadable from Cosmos").
            Order = new List<WebSearchOrderEntry>(order),
            HostedClaudeDisabled = !hostedClaude,
            AnyPublicUrlAllowed = anyPublicUrl,
        });

    public Task<UserWebSearchConfig> SetKeyAsync(string provider, string ciphertext)
    {
        if (!WebSearchProviders.IsKeyed(provider))
        {
            throw new ArgumentException($"'{provider}' has no API key.", nameof(provider));
        }

        return string.IsNullOrEmpty(ciphertext)
            ? GetAsync()
            : BumpAsync(WithKey(state.State.Config, provider, ciphertext));
    }

    public Task<UserWebSearchConfig> ClearKeyAsync(string provider)
    {
        var config = state.State.Config;
        return WebSearchProviders.IsKeyed(provider) && config.CiphertextFor(provider) is not null
            ? BumpAsync(WithKey(config, provider, null))
            : Task.FromResult(config);
    }

    private static UserWebSearchConfig WithKey(UserWebSearchConfig config, string provider, string? ciphertext) =>
        provider switch
        {
            WebSearchProviders.Tavily => config with { TavilyKeyCiphertext = ciphertext },
            WebSearchProviders.Exa => config with { ExaKeyCiphertext = ciphertext },
            _ => config with { FirecrawlKeyCiphertext = ciphertext },
        };

    // Every write bumps the monotonic version the resolver keys its cache on (ADR 0157).
    private async Task<UserWebSearchConfig> BumpAsync(UserWebSearchConfig next)
    {
        state.State.Config = next with { Version = next.Version + 1 };
        await state.WriteStateAsync();
        return state.State.Config;
    }
}
