using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// <see cref="ICanvasBlobs"/> on the local volume (<c>Storage:Provider = local</c>): the canvas keys become files under
/// the canvas folder. <see cref="LocalFileStore.Resolve"/> is the path-safety gate: a key it refuses (a <c>..</c> segment,
/// a device name) throws <see cref="ArgumentException"/>, which the canvas service never sees because every segment is
/// <see cref="Uri.EscapeDataString(string)"/>-escaped first. It holds no logic, like <see cref="AzureCanvasBlobs"/>.
/// </summary>
public sealed class FileCanvasBlobs(LocalFileStore files) : ICanvasBlobs
{
    private const string Folder = "canvas/";

    public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default)
        => files.ReadAsync(Folder + key, cancellationToken);

    public Task PutAsync(string key, byte[] content, CancellationToken cancellationToken = default)
        => files.WriteAsync(Folder + key, content, cancellationToken);

    public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        => files.DeleteAsync(Folder + key);

    public async Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        foreach (var item in files.List(Folder + prefix))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await files.DeleteAsync(item.Key);
        }
    }
}
