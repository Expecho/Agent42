namespace Agent42.Agents;

/// <summary>
/// Stores a signed-in user's own Google Maps key (canvas map widget, ADR 0167). The grain key is the user id, like
/// <see cref="IUserWebSearchConfigGrain"/>. The key is stored as <b>ciphertext</b> only; a blank ciphertext on
/// <see cref="SetKeyAsync"/> never clears (use <see cref="ClearKeyAsync"/>).
/// </summary>
[Alias("Agent42.Agents.IUserMapsConfigGrain")]
public interface IUserMapsConfigGrain : IGrainWithStringKey
{
    /// <summary>The user's config, or <see cref="UserMapsConfig.Empty"/> when never saved.</summary>
    [Alias("GetAsync")]
    Task<UserMapsConfig> GetAsync();

    /// <summary>Stores an already-encrypted key and bumps the version. A blank ciphertext is ignored.</summary>
    [Alias("SetKeyAsync")]
    Task<UserMapsConfig> SetKeyAsync(string ciphertext);

    /// <summary>Removes the stored key, bumping the version only if one was stored.</summary>
    [Alias("ClearKeyAsync")]
    Task<UserMapsConfig> ClearKeyAsync();
}
