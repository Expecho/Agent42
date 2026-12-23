using System.Security.Cryptography;

namespace Agent42.Agents;

/// <summary>
/// The version of a blob on a store with no ETag (memory, the local volume): a hash of its bytes. Equal bytes are an equal version, which is
/// enough for the compare-and-set of ADR 0175, because every writer changes at least a timestamp or a status.
/// </summary>
public static class ContentVersion
{
    public static string Of(ReadOnlySpan<byte> content) => Convert.ToBase64String(SHA256.HashData(content));
}
