using System.Collections.Concurrent;
using System.Collections.Frozen;

namespace Tempo.Certificates.Application;

/// <summary>
/// Port of secret_cache.py: a process-local cache of the worker's own secrets,
/// each kept at most five minutes. A failed read removes the entry, so an
/// expired value is never served when Key Vault is unavailable.
/// </summary>
public sealed class SecretCache : ISecretSource
{
    /// <summary>The only secrets the worker may read (design section 3.3).</summary>
    public static readonly FrozenSet<string> Names = FrozenSet.ToFrozenSet(
    [
        "spaceship-credentials",
        "acme-account-key",
        "acme-staging-roots",
        "acme-account-uri-staging",
        "acme-account-uri-production",
        "acme-account-uri",
    ], StringComparer.Ordinal);

    private static readonly TimeSpan MaximumLifetime = TimeSpan.FromMinutes(5);

    private readonly ISecretSource source;
    private readonly TimeProvider time;
    private readonly TimeSpan lifetime;
    private readonly ConcurrentDictionary<string, (long ReadAt, string Value)> entries = new(StringComparer.Ordinal);

    public SecretCache(ISecretSource source, TimeProvider time, TimeSpan? lifetime = null)
    {
        this.lifetime = lifetime ?? MaximumLifetime;
        if (this.lifetime <= TimeSpan.Zero || this.lifetime > MaximumLifetime)
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime), "Secret cache lifetime must be at most five minutes.");
        }

        this.source = source;
        this.time = time;
    }

    public async Task<string> GetSecretAsync(string name, CancellationToken cancellationToken)
    {
        if (!Names.Contains(name))
        {
            throw new ArgumentException("Unexpected worker secret.", nameof(name));
        }

        if (entries.TryGetValue(name, out var entry) && time.GetElapsedTime(entry.ReadAt) < lifetime)
        {
            return entry.Value;
        }

        entries.TryRemove(name, out _);
        var readAt = time.GetTimestamp();
        var value = await source.GetSecretAsync(name, cancellationToken).ConfigureAwait(false);
        entries[name] = (readAt, value);
        return value;
    }

    /// <summary>Drops the named entries, e.g. after the provider rejected the credentials.</summary>
    public void Invalidate(params string[] names)
    {
        foreach (var name in names)
        {
            entries.TryRemove(name, out _);
        }
    }
}
