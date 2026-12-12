namespace Tempo.Certificates.Application;

/// <summary>
/// The <c>DeviceState</c> table joined with the read-only <c>DeviceRegistry</c>
/// (store.py <c>TableStore</c>). Writes are optimistic: they succeed only if the
/// row's <see cref="DeviceRow.ETag"/> is still current.
/// </summary>
public interface IDeviceStateStore
{
    /// <summary>The lane row with its registry identity; null if the device is not registered.</summary>
    Task<DeviceRow?> GetAsync(string identifier, string lane, CancellationToken cancellationToken);

    /// <summary>
    /// Atomically records <c>nonce-&lt;nonce&gt;</c> (expiring at <paramref name="expires"/>)
    /// and writes the row. False if the row changed since it was read; nothing is
    /// written then. Throws <c>replayed_request</c> (409) if the nonce was used.
    /// </summary>
    Task<bool> AcceptAsync(DeviceRow row, string nonce, long expires, CancellationToken cancellationToken);

    /// <summary>Writes the row if its ETag is current; false otherwise.</summary>
    Task<bool> ReplaceAsync(DeviceRow row, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes at most <paramref name="limit"/> nonces that expired before
    /// <paramref name="now"/>, for one device or for all, and returns the count.
    /// </summary>
    Task<int> ExpireNoncesAsync(long now, string? identifier, int limit, CancellationToken cancellationToken);

    /// <summary>Enabled rows of either lane whose job is due: pending, or running with an expired lease.</summary>
    IAsyncEnumerable<DeviceRow> CandidatesAsync(long now, CancellationToken cancellationToken);

    /// <summary>The fleet issuance row (<c>PartitionKey=fleet</c>, <c>RowKey=issuance</c>); empty if not yet written.</summary>
    Task<FleetIssuance> GetFleetIssuanceAsync(CancellationToken cancellationToken);

    /// <summary>Writes the fleet issuance row if its ETag is current; false otherwise.</summary>
    Task<bool> ReplaceFleetIssuanceAsync(FleetIssuance issuance, CancellationToken cancellationToken);

    /// <summary>The fleet expiry-check row (<c>PartitionKey=fleet</c>, <c>RowKey=expiry</c>); 0 and no ETag if not yet written.</summary>
    Task<ExpiryCheck> GetExpiryCheckAsync(CancellationToken cancellationToken);

    /// <summary>Writes the expiry-check row if its ETag is current; false otherwise.</summary>
    Task<bool> ReplaceExpiryCheckAsync(ExpiryCheck check, CancellationToken cancellationToken);

    /// <summary>Counts enabled devices whose certificate expires before <paramref name="time"/>.</summary>
    Task<int> CountCertificatesExpiringBeforeAsync(long time, CancellationToken cancellationToken);
}

/// <summary>Recent fleet issuances: Unix times separated by spaces, and the row's ETag (null if not yet written).</summary>
public sealed record FleetIssuance(string History, string? ETag);

/// <summary>When the hourly expiry check last completed (Unix time, 0 if never), and the row's ETag.</summary>
public sealed record ExpiryCheck(long LastCompleted, string? ETag);
