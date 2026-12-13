namespace Agent42.Agents;

/// <summary>
/// A user's Google Maps key (canvas map widget, ADR 0167): the key as <b>ciphertext</b> (the API encrypts before the grain,
/// the grain never sees plaintext) and a <see cref="Version"/> bumped on every write. No key means no map renders: there is
/// deliberately no operator fallback (ADR 0019/0030).
/// </summary>
[GenerateSerializer]
[Alias("Agent42.Agents.UserMapsConfig")]
public sealed record UserMapsConfig(
    [property: Id(0)] string? KeyCiphertext = null,
    [property: Id(1)] int Version = 0)
{
    /// <summary>A factory (fresh instance per access), never a cached singleton: Orleans' copier mutates a shared default.</summary>
    public static UserMapsConfig Empty => new();

    public bool HasKey => !string.IsNullOrEmpty(KeyCiphertext);
}
