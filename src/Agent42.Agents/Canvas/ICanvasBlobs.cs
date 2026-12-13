using System.Collections.Concurrent;

namespace Agent42.Agents;

/// <summary>
/// The narrow Blob seam for canvas widget content. Grain state holds metadata only; content lives here, one
/// unique key per write (<see cref="CanvasKeys.BlobKey"/>). A port: each host registers its own (Azure, local
/// files, in memory); <c>AddAgent42Silo()</c> does not, because no grain needs it, only the Backend's service.
/// </summary>
public interface ICanvasBlobs
{
    /// <summary>The blob's bytes, or null when it doesn't exist.</summary>
    Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces a blob.</summary>
    Task PutAsync(string key, byte[] content, CancellationToken cancellationToken = default);

    /// <summary>Deletes a blob; a missing blob is not an error.</summary>
    Task DeleteAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Deletes every blob whose key starts with <paramref name="prefix"/> (a canvas, via <see cref="CanvasKeys.BlobPrefix"/>).</summary>
    Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default);
}

/// <summary>Grain and blob key layout for the canvas. Every segment is escaped, so none can add a level.</summary>
public static class CanvasKeys
{
    /// <summary>The <see cref="ICanvasGrain"/> key: <c>{userId}/{canvasId}</c>.</summary>
    public static string GrainKey(string userId, string canvasId) => $"{Escape(userId)}/{Escape(canvasId)}";

    /// <summary>A widget content blob: <c>{userId}/{canvasId}/{widgetId}/{rev}</c>. Unique per write.</summary>
    public static string BlobKey(string userId, string canvasId, string widgetId, int rev)
        => $"{BlobPrefix(userId, canvasId)}{Escape(widgetId)}/{rev}";

    /// <summary>An uploaded image's content blob: the same key shape with <see cref="CanvasImages.BlobKeySuffix"/>, holding the raw image bytes.</summary>
    public static string ImageBlobKey(string userId, string canvasId, string widgetId, int rev)
        => BlobKey(userId, canvasId, widgetId, rev) + CanvasImages.BlobKeySuffix;

    /// <summary>True for a content blob that holds uploaded image bytes rather than UTF-8 text.</summary>
    public static bool IsImageBlob(string key) => key.EndsWith(CanvasImages.BlobKeySuffix, StringComparison.Ordinal);

    /// <summary>The prefix of every blob of one canvas (trailing slash, so canvas <c>a</c> never matches <c>ab</c>).</summary>
    public static string BlobPrefix(string userId, string canvasId) => $"{Escape(userId)}/{Escape(canvasId)}/";

    private static string Escape(string segment) => Uri.EscapeDataString(segment);
}

/// <summary>In-memory <see cref="ICanvasBlobs"/> for DevHost and tests: lost on restart, which is fine offline.</summary>
public sealed class InMemoryCanvasBlobs : ICanvasBlobs
{
    private readonly ConcurrentDictionary<string, byte[]> _blobs = new(StringComparer.Ordinal);

    /// <summary>The keys currently held, ordered. For tests.</summary>
    public IReadOnlyList<string> Keys => [.. _blobs.Keys.Order(StringComparer.Ordinal)];

    public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default)
        => Task.FromResult(_blobs.TryGetValue(key, out var content) ? content.ToArray() : null);

    public Task PutAsync(string key, byte[] content, CancellationToken cancellationToken = default)
    {
        _blobs[key] = content.ToArray();
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        _blobs.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        foreach (var key in _blobs.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)))
        {
            _blobs.TryRemove(key, out _);
        }

        return Task.CompletedTask;
    }
}
