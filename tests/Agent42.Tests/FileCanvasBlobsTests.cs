using Agent42.Agents;
using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>
/// AC15: the file adapter behaves like <see cref="InMemoryCanvasBlobs"/> for put/get/delete/delete-by-prefix, never lets a key
/// leave the root, and the <c>canvas</c> container is the same literal in code and Bicep.
/// </summary>
public sealed class FileCanvasBlobsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "agent42-canvas-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    public static IEnumerable<object[]> Stores()
    {
        yield return [new Func<string, ICanvasBlobs>(root => new FileCanvasBlobs(new LocalFileStore(root)))];
        yield return [new Func<string, ICanvasBlobs>(_ => new InMemoryCanvasBlobs())];
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task PutGetOverwriteDelete_RoundTrip(Func<string, ICanvasBlobs> make)
    {
        var blobs = make(_root);
        var key = CanvasKeys.BlobKey("user@x.com", "c1", "w1", 1);

        Assert.Null(await blobs.GetAsync(key));
        await blobs.PutAsync(key, [1, 2, 3]);
        Assert.Equal(new byte[] { 1, 2, 3 }, await blobs.GetAsync(key));

        await blobs.PutAsync(key, [9]);
        Assert.Equal(new byte[] { 9 }, await blobs.GetAsync(key));

        await blobs.DeleteAsync(key);
        Assert.Null(await blobs.GetAsync(key));
        await blobs.DeleteAsync(key);
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task DeleteByPrefix_RemovesOnlyThatCanvas(Func<string, ICanvasBlobs> make)
    {
        var blobs = make(_root);
        var a1 = CanvasKeys.BlobKey("u", "a", "w1", 1);
        var a2 = CanvasKeys.BlobKey("u", "a", "w2", 3);
        var ab = CanvasKeys.BlobKey("u", "ab", "w1", 1);
        var other = CanvasKeys.BlobKey("v", "a", "w1", 1);
        foreach (var key in new[] { a1, a2, ab, other })
        {
            await blobs.PutAsync(key, [1]);
        }

        await blobs.DeleteByPrefixAsync(CanvasKeys.BlobPrefix("u", "a"));

        Assert.Null(await blobs.GetAsync(a1));
        Assert.Null(await blobs.GetAsync(a2));
        Assert.NotNull(await blobs.GetAsync(ab));
        Assert.NotNull(await blobs.GetAsync(other));
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task DeleteByPrefix_OfAnUnknownCanvas_IsANoOp(Func<string, ICanvasBlobs> make)
    {
        var thrown = await Record.ExceptionAsync(() => make(_root).DeleteByPrefixAsync(CanvasKeys.BlobPrefix("nobody", "nothing")));

        Assert.Null(thrown);
    }

    [Theory]
    [InlineData("..", "c")]
    [InlineData("u", "..")]
    [InlineData("u", ".")]
    [InlineData("con", "c")]
    public async Task TraversalStyleSegments_AreRefusedNotFollowed(string userId, string canvasId)
    {
        var blobs = new FileCanvasBlobs(new LocalFileStore(_root));
        var key = CanvasKeys.BlobKey(userId, canvasId, "w", 1);

        await Assert.ThrowsAsync<ArgumentException>(() => blobs.PutAsync(key, [1]));
        await Assert.ThrowsAsync<ArgumentException>(() => blobs.GetAsync(key));
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData("..\\x")]
    [InlineData("a/c:d")]
    public async Task EscapedSegments_NeverAddALevelOrLeaveTheRoot(string hostile)
    {
        var blobs = new FileCanvasBlobs(new LocalFileStore(_root));
        var key = CanvasKeys.BlobKey("u", hostile, "w", 1);

        await blobs.PutAsync(key, [7]);

        Assert.Equal(new byte[] { 7 }, await blobs.GetAsync(key));
        var written = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Single();
        Assert.StartsWith(Path.Combine(_root, "canvas", "u") + Path.DirectorySeparatorChar, written);
    }

    [Fact]
    public void ContainerName_IsTheSameLiteralInCodeAndBicep()
    {
        var bicep = File.ReadAllText(Path.Combine(RepoRoot(), "infra", "modules", "storage.bicep")).ReplaceLineEndings("\n");
        var block = bicep[bicep.IndexOf("resource canvasContainer", StringComparison.Ordinal)..];
        block = block[..block.IndexOf("\n}", StringComparison.Ordinal)];

        Assert.Equal("canvas", AzureCanvasBlobs.ContainerName);
        Assert.Contains($"name: '{AzureCanvasBlobs.ContainerName}'", block);
        Assert.Contains("publicAccess: 'None'", block);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Agent42.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.True(dir is not null, "Could not locate repo root (Agent42.slnx) from " + AppContext.BaseDirectory);
        return dir!.FullName;
    }
}
