using System.Globalization;
using Microsoft.Extensions.Logging;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Application.Tests;

/// <summary>A settable clock: wall time in Unix seconds, monotonic time that only moves on <see cref="Advance"/>.</summary>
internal sealed class TestClock(long now = TestDevice.Now) : TimeProvider
{
    private long ticks;

    public long Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(Now);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => ticks;

    public void Advance(TimeSpan by) => ticks += by.Ticks;
}

/// <summary>Captures each rendered log line, as caplog does in the Python tests.</summary>
internal sealed class RecordingLogger : ILogger
{
    public List<(LogLevel Level, string Message)> Lines { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Lines.Add((logLevel, formatter(state, exception)));
}

/// <summary>
/// Port of test_service.py's <c>MemoryStore</c>: one registry entry per device
/// and one row per lane, with integer ETags, a nonce set and the same atomic
/// accept (nonce and row together, or neither).
/// </summary>
internal sealed class MemoryDeviceStore : IDeviceStateStore
{
    private readonly Dictionary<string, (string PublicKey, string Hostname, bool Enabled)> registry = new(StringComparer.Ordinal);
    private readonly Dictionary<(string, string), DeviceRow> rows = [];

    public HashSet<string> Nonces { get; } = new(StringComparer.Ordinal);

    public List<(long Now, string? Identifier, int Limit)> Sweeps { get; } = [];

    public Exception? SweepFailure { get; set; }

    /// <summary>How many of the next accepts lose to a concurrent writer (a 412 in the Table batch).</summary>
    public int Contention { get; set; }

    public int AcceptCalls { get; private set; }

    public int Writes { get; private set; }

    public void Register(TestDevice device, bool enabled = true, string? hostname = null) =>
        registry[device.Id] = (device.PublicKeyPem, hostname ?? device.Hostname, enabled);

    /// <summary>The stored row, as the next reader would see it.</summary>
    public DeviceRow? Row(string identifier, string lane) =>
        rows.TryGetValue((identifier, lane), out var row) ? row with { } : null;

    /// <summary>Changes a stored row in place, as another writer would, and moves its ETag.</summary>
    public void Update(string identifier, string lane, Action<DeviceRow> change)
    {
        var row = Read(identifier, lane)!;
        change(row);
        Store(row);
    }

    public Task<DeviceRow?> GetAsync(string identifier, string lane, CancellationToken cancellationToken) =>
        Task.FromResult(Read(identifier, lane));

    public Task<bool> AcceptAsync(DeviceRow row, string nonce, long expires, CancellationToken cancellationToken)
    {
        AcceptCalls++;
        if (Nonces.Contains(nonce))
        {
            throw new RejectedRequestException("replayed_request", 409);
        }

        if (Contention > 0)
        {
            Contention--;
            return Task.FromResult(false);
        }

        if (!Current(row))
        {
            return Task.FromResult(false);
        }

        Nonces.Add(nonce);
        Store(row);
        return Task.FromResult(true);
    }

    public Task<bool> ReplaceAsync(DeviceRow row, CancellationToken cancellationToken)
    {
        if (!Current(row))
        {
            return Task.FromResult(false);
        }

        Store(row);
        return Task.FromResult(true);
    }

    public Task<int> ExpireNoncesAsync(long now, string? identifier, int limit, CancellationToken cancellationToken)
    {
        Sweeps.Add((now, identifier, limit));
        return SweepFailure is null ? Task.FromResult(0) : Task.FromException<int>(SweepFailure);
    }

    private DeviceRow? Read(string identifier, string lane)
    {
        if (!registry.TryGetValue(identifier, out var identity))
        {
            return null;
        }

        var stored = rows.TryGetValue((identifier, lane), out var row)
            ? row
            : new DeviceRow { Identifier = identifier, Lane = lane, PublicKey = "", Hostname = "", Enabled = false };
        return stored with { PublicKey = identity.PublicKey, Hostname = identity.Hostname, Enabled = identity.Enabled };
    }

    private bool Current(DeviceRow row) =>
        row.ETag == (rows.TryGetValue((row.Identifier, row.Lane), out var stored) ? stored.ETag : null);

    private void Store(DeviceRow row)
    {
        Writes++;
        var etag = rows.TryGetValue((row.Identifier, row.Lane), out var stored) ? int.Parse(stored.ETag!, CultureInfo.InvariantCulture) + 1 : 1;
        rows[(row.Identifier, row.Lane)] = row with { ETag = etag.ToString(CultureInfo.InvariantCulture) };
    }
}

/// <summary>A Key Vault stand-in that answers from a script of values and failures.</summary>
internal sealed class ScriptedSecretSource(params object[] script) : ISecretSource
{
    private int next;

    public List<string> Reads { get; } = [];

    public Task<string> GetSecretAsync(string name, CancellationToken cancellationToken)
    {
        Reads.Add(name);
        return script[next++] switch
        {
            Exception failure => Task.FromException<string>(failure),
            var value => Task.FromResult((string)value),
        };
    }
}
