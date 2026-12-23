using Microsoft.Extensions.Configuration;
using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>The production Azure deployment must name its Cosmos index containers (ADR 0177, plan R12), or each replica would get a private in-memory index.</summary>
public sealed class StartupAssertTests
{
    private const string Prod = "https://acct.blob.core.windows.net";

    private static IConfiguration Config(params (string Key, string? Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value)).Build();

    [Fact]
    public void AzureProvider_MissingIndexConfig_FailsStartup()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ProdStoreAssert.Check(Config(("Storage:BlobEndpoint", Prod))));

        Assert.Contains("Cosmos:DocChunksContainerName", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Cosmos:ChatMessagesContainerName", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AzureProvider_OneIndexMissing_NamesOnlyThatOne()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ProdStoreAssert.Check(Config(
            ("Storage:BlobEndpoint", Prod), ("Cosmos:DocChunksContainerName", "doc-chunks"), ("Cosmos:ChatMessagesContainerName", " "))));

        Assert.Contains("ChatMessagesContainerName", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("DocChunksContainerName", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AzureProvider_FullyConfigured_Starts()
        => ProdStoreAssert.Check(Config(
            ("Storage:BlobEndpoint", Prod), ("Cosmos:DocChunksContainerName", "doc-chunks"), ("Cosmos:ChatMessagesContainerName", "chat-messages")));

    // The AppHost's Azurite/emulator path and DevHost keep the in-memory twins on purpose.
    [Fact]
    public void UnderTheAppHostOrWithoutABlobEndpoint_TheInMemoryFallbackIsAllowed()
    {
        ProdStoreAssert.Check(Config(("ConnectionStrings:blobs", "UseDevelopmentStorage=true"), ("Storage:BlobEndpoint", Prod)));
        ProdStoreAssert.Check(Config());
        Assert.False(ProdStoreAssert.IsProductionAzure(Config()));
    }
}