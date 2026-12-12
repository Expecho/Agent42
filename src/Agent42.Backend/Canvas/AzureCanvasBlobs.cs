using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// The Azure Blob adapter under the canvas service: the private <c>canvas</c> container. It holds no logic, because the
/// keys arrive already escaped (<see cref="CanvasKeys"/>). The container's data role is account-scoped
/// (<c>infra/modules/storage-role-assignment.bicep</c>), so it needed a Bicep container and no new role assignment.
/// </summary>
public sealed class AzureCanvasBlobs(BlobServiceClient serviceClient) : ICanvasBlobs
{
    // A fixed literal, like AzureFleetBlobs': infra/modules/storage.bicep creates the same name.
    public const string ContainerName = "canvas";

    private readonly BlobContainerClient _container = serviceClient.GetBlobContainerClient(ContainerName);

    public async Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            return (await _container.GetBlobClient(key).DownloadContentAsync(cancellationToken)).Value.Content.ToArray();
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task PutAsync(string key, byte[] content, CancellationToken cancellationToken = default)
    {
        await EnsureContainerAsync(cancellationToken);
        await _container.GetBlobClient(key).UploadAsync(new BinaryData(content), overwrite: true, cancellationToken);
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        => await _container.GetBlobClient(key).DeleteIfExistsAsync(cancellationToken: cancellationToken);

    public async Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        try
        {
            await foreach (var item in _container.GetBlobsAsync(new GetBlobsOptions { Prefix = prefix }, cancellationToken))
            {
                await _container.GetBlobClient(item.Name).DeleteIfExistsAsync(cancellationToken: cancellationToken);
            }
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // No container yet (local Azurite before the first write): nothing to delete.
        }
    }

    // NOT SAS code, despite the property name: a shared-key client is local Azurite / AppHost, where no container is
    // pre-created. In production Bicep creates it and the identity client cannot (AzureFleetBlobs' comment).
    private async Task EnsureContainerAsync(CancellationToken cancellationToken)
    {
        if (_container.CanGenerateSasUri)
        {
            await _container.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
        }
    }
}
