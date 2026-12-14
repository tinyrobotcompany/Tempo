using Tempo.Certificates.Application;

namespace Tempo.Certificates.Worker;

/// <summary>Stands in for backup storage whose settings are missing: every use fails, so the export logs <c>registry_backup_failed</c>.</summary>
internal sealed class UnconfiguredBackup : IRegistryRows, IBackupBlobs
{
    public static readonly UnconfiguredBackup Instance = new();

    private UnconfiguredBackup()
    {
    }

    public IAsyncEnumerable<IReadOnlyDictionary<string, object>> ListAsync(CancellationToken cancellationToken) => throw NotConfigured();

    public Task<IReadOnlyDictionary<string, object>?> GetAsync(string partitionKey, string rowKey, CancellationToken cancellationToken) => throw NotConfigured();

    public Task<bool> AddAsync(IReadOnlyDictionary<string, object> row, CancellationToken cancellationToken) => throw NotConfigured();

    public Task CreateAsync(string name, byte[] body, CancellationToken cancellationToken) => throw NotConfigured();

    public Task<byte[]> ReadAsync(string name, CancellationToken cancellationToken) => throw NotConfigured();

    public Task<IReadOnlyList<string>> NamesAsync(CancellationToken cancellationToken) => throw NotConfigured();

    private static InvalidOperationException NotConfigured() => new("Registry backup storage is not configured (BACKUP_BLOB_ENDPOINT, BACKUP_CLIENT_ID).");
}
