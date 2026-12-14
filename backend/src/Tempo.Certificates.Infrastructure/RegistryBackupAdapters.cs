using System.Runtime.CompilerServices;
using Azure;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Tempo.Certificates.Application;

namespace Tempo.Certificates.Infrastructure;

/// <summary><c>DeviceRegistry</c> rows for the backup and restore: values as the table stores them, without ETag or Timestamp.</summary>
public sealed class TableRegistryRows(TableClient registry) : IRegistryRows
{
    public async IAsyncEnumerable<IReadOnlyDictionary<string, object>> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var entity in registry.QueryAsync<TableEntity>(cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            yield return Plain(entity);
        }
    }

    public async Task<IReadOnlyDictionary<string, object>?> GetAsync(string partitionKey, string rowKey, CancellationToken cancellationToken)
    {
        var found = await registry.GetEntityIfExistsAsync<TableEntity>(partitionKey, rowKey, cancellationToken: cancellationToken).ConfigureAwait(false);
        return found.HasValue ? Plain(found.Value!) : null;
    }

    public async Task<bool> AddAsync(IReadOnlyDictionary<string, object> row, CancellationToken cancellationToken)
    {
        var entity = new TableEntity();
        foreach (var (key, value) in row)
        {
            entity[key] = value;
        }

        try
        {
            await registry.AddEntityAsync(entity, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (RequestFailedException failure) when (failure.Status == 409)
        {
            return false;
        }
    }

    private static Dictionary<string, object> Plain(TableEntity entity) =>
        entity.Where(pair => pair.Key is not ("odata.etag" or "Timestamp")).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
}

/// <summary>The <c>device-registry-backups</c> container: create-only, under <c>device-registry/</c>.</summary>
public sealed class BlobBackupStore(BlobContainerClient container) : IBackupBlobs
{
    private const string Prefix = "device-registry/";

    public Task CreateAsync(string name, byte[] body, CancellationToken cancellationToken) =>
        // If-None-Match: * never replaces a backup (immutability forbids it too).
        container.GetBlobClient(name).UploadAsync(
            BinaryData.FromBytes(body),
            new BlobUploadOptions { Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All }, HttpHeaders = new BlobHttpHeaders { ContentType = "application/json" } },
            cancellationToken);

    public async Task<byte[]> ReadAsync(string name, CancellationToken cancellationToken) =>
        (await container.GetBlobClient(name).DownloadContentAsync(cancellationToken).ConfigureAwait(false)).Value.Content.ToArray();

    public async Task<IReadOnlyList<string>> NamesAsync(CancellationToken cancellationToken)
    {
        var names = new List<string>();
        await foreach (var blob in container.GetBlobsAsync(new GetBlobsOptions { Prefix = Prefix }, cancellationToken).ConfigureAwait(false))
        {
            names.Add(blob.Name);
        }

        return [.. names.Order(StringComparer.Ordinal)];
    }
}
