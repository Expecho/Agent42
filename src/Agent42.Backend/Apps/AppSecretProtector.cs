using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace Agent42.Backend;

/// <summary>Encrypts app secrets on the host's Data Protection key ring, under their own purpose (ADR 0182).</summary>
public interface IAppSecretProtector
{
    string Protect(string plaintext);

    /// <summary>The plaintext, or null when the ciphertext cannot be read (a rotated key ring).</summary>
    string? Unprotect(string ciphertext);
}

/// <inheritdoc cref="IAppSecretProtector"/>
public sealed class AppSecretProtector(IDataProtectionProvider provider, ILogger<AppSecretProtector> logger)
    : IAppSecretProtector
{
    private readonly IDataProtector _protector = provider.CreateProtector("Agent42.Apps.Secret.v1");

    public string Protect(string plaintext) => _protector.Protect(plaintext);

    public string? Unprotect(string ciphertext)
    {
        try
        {
            return _protector.Unprotect(ciphertext);
        }
        catch (CryptographicException ex)
        {
            logger.LogWarning(ex, "A stored app secret could not be decrypted; treating it as unset.");
            return null;
        }
    }
}
