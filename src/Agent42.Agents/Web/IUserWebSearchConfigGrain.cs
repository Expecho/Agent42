namespace Agent42.Agents;

/// <summary>
/// Stores a signed-in user's web-search settings (ADR 0157). The grain key is the user id, like
/// <see cref="IUserProviderConfigGrain"/>. A singleton per user, with a version read the resolver polls to invalidate its cache.
/// Keys are stored as <b>ciphertext</b> only; a blank ciphertext on <see cref="SetKeyAsync"/> never clears (use <see cref="ClearKeyAsync"/>).
/// </summary>
[Alias("Agent42.Agents.IUserWebSearchConfigGrain")]
public interface IUserWebSearchConfigGrain : IGrainWithStringKey
{
    /// <summary>The user's settings, or <see cref="UserWebSearchConfig.Empty"/> when never saved.</summary>
    [Alias("GetAsync")]
    Task<UserWebSearchConfig> GetAsync();

    /// <summary>The current version, bumped on every write. A cheap poll for cache invalidation.</summary>
    [Alias("GetVersionAsync")]
    Task<int> GetVersionAsync();

    /// <summary>Replaces the order, the hosted-Claude switch and the any-public-URL switch (ADR 0164; keys untouched) and bumps the version.</summary>
    [Alias("SaveSettingsAsync")]
    Task<UserWebSearchConfig> SaveSettingsAsync(IReadOnlyList<WebSearchOrderEntry> order, bool hostedClaude, bool anyPublicUrl);

    /// <summary>Stores an already-encrypted key for a keyed provider and bumps the version. A blank ciphertext is ignored (keeps the stored key).</summary>
    [Alias("SetKeyAsync")]
    Task<UserWebSearchConfig> SetKeyAsync(string provider, string ciphertext);

    /// <summary>Removes the stored key of a keyed provider, bumping the version only if one was stored.</summary>
    [Alias("ClearKeyAsync")]
    Task<UserWebSearchConfig> ClearKeyAsync(string provider);
}
