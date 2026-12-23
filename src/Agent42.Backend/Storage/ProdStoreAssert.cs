namespace Agent42.Backend;

/// <summary>
/// Startup assert for the Azure provider in production (ADR 0177, plan R12). The document index and the chat search index fall back to an
/// IN-MEMORY twin when their Cosmos container name is blank, which is right under the AppHost's emulator and in DevHost, and wrong in
/// production: a replica that lost the env var would silently get a private RAG and search store that the next replica cannot see. So where the
/// deployment is real, a blank name fails the start. "Real" is the branch that already gates the Data Protection key ring: the blob endpoint is
/// set and the Aspire/Azurite <c>blobs</c> connection string is not.
/// </summary>
public static class ProdStoreAssert
{
    /// <summary>The indexes a production deployment must have, as configuration key and what depends on it.</summary>
    private static readonly (string Key, string What)[] Required =
    [
        ("Cosmos:DocChunksContainerName", "the document index (RAG)"),
        ("Cosmos:ChatMessagesContainerName", "the chat search index"),
    ];

    /// <summary>Whether this configuration is a production Azure deployment.</summary>
    public static bool IsProductionAzure(IConfiguration configuration)
        => string.IsNullOrWhiteSpace(configuration.GetConnectionString("blobs")) && !string.IsNullOrWhiteSpace(configuration["Storage:BlobEndpoint"]);

    /// <summary>Throws, naming each missing key, when a production Azure deployment has a blank index container name.</summary>
    public static void Check(IConfiguration configuration)
    {
        if (!IsProductionAzure(configuration))
        {
            return;
        }

        var missing = Required.Where(r => string.IsNullOrWhiteSpace(configuration[r.Key])).Select(r => $"{r.Key} ({r.What})").ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "A production Azure deployment must configure its Cosmos index containers, or each replica would use a private in-memory index: "
                + string.Join(", ", missing) + ".");
        }
    }
}