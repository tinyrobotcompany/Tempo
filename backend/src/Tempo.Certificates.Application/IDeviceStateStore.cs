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
}
