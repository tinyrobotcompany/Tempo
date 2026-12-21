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

    /// <summary>Runs during each sweep, for example to let time pass.</summary>
    public Action? OnSweep { get; set; }

    public Task<int> ExpireNoncesAsync(long now, string? identifier, int limit, CancellationToken cancellationToken)
    {
        Calls.Add("sweep");
        OnSweep?.Invoke();
        Sweeps.Add((now, identifier, limit));
        return SweepFailure is null ? Task.FromResult(0) : Task.FromException<int>(SweepFailure);
    }

    public FleetIssuance Fleet { get; set; } = new("", null);

    /// <summary>How many of the next fleet writes lose to another worker's write.</summary>
    public int FleetContention { get; set; }

    public async IAsyncEnumerable<DeviceRow> CandidatesAsync(long now, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        Calls.Add("candidates");
        if (CandidatesFailure is not null)
        {
            throw CandidatesFailure;
        }

        foreach (var (identifier, lane) in rows.Keys.ToList())
        {
            if (Read(identifier, lane) is { Enabled: true, State: "pending" or "running" } row && (row.NextAttempt ?? now + 1) <= now)
            {
                yield return row;
            }
        }
    }

    public ExpiryCheck Expiry { get; set; } = new(0, null);

    /// <summary>When set, counting expiring certificates fails with it.</summary>
    public Exception? ExpiryFailure { get; set; }

    /// <summary>When set, enumerating candidates fails with it.</summary>
    public Exception? CandidatesFailure { get; set; }

    public List<string> Calls { get; } = [];

    public Task<ExpiryCheck> GetExpiryCheckAsync(CancellationToken cancellationToken) => Task.FromResult(Expiry);

    public Task<bool> ReplaceExpiryCheckAsync(ExpiryCheck check, CancellationToken cancellationToken)
    {
        if (check.ETag != Expiry.ETag)
        {
            return Task.FromResult(false);
        }

        Expiry = check with { ETag = (int.Parse(Expiry.ETag ?? "0", CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture) };
        return Task.FromResult(true);
    }

    /// <summary>Runs while counting, e.g. to let another worker complete the check first.</summary>
    public Action? OnCount { get; set; }

    public Task<int> CountCertificatesExpiringBeforeAsync(long time, CancellationToken cancellationToken)
    {
        Calls.Add("count");
        OnCount?.Invoke();
        return ExpiryFailure is not null
            ? Task.FromException<int>(ExpiryFailure)
            : Task.FromResult(rows.Keys
                .Select(key => Read(key.Item1, key.Item2)!)
                .Count(row => row is { Enabled: true, Lane: DeviceLane.Device, ExpiresAt: { } expires } && expires < time));
    }

    public Task<FleetIssuance> GetFleetIssuanceAsync(CancellationToken cancellationToken) => Task.FromResult(Fleet);

    public Task<bool> ReplaceFleetIssuanceAsync(FleetIssuance issuance, CancellationToken cancellationToken)
    {
        var next = (int.Parse(Fleet.ETag ?? "0", CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture);
        if (FleetContention > 0)
        {
            FleetContention--;
            Fleet = Fleet with { ETag = next };
            return Task.FromResult(false);
        }

        if (issuance.ETag != Fleet.ETag)
        {
            return Task.FromResult(false);
        }

        Fleet = issuance with { ETag = next };
        return Task.FromResult(true);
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

/// <summary>Port of the Python tests' <c>DNS</c> double: records every call.</summary>
internal sealed class RecordingDns : IDnsProvider
{
    public List<(string Hostname, string Value)> Removed { get; } = [];

    /// <summary>Each call: the hostname, the new address and the space-separated addresses to delete.</summary>
    public List<(string Hostname, string Address, string Stale)> Addresses { get; } = [];

    public Exception? Failure { get; set; }

    public List<(string Hostname, string Value)> Published { get; } = [];

    public Task PutChallengeAsync(string hostname, string value, CancellationToken cancellationToken)
    {
        Published.Add((hostname, value));
        return Task.CompletedTask;
    }

    public Task RemoveChallengeAsync(string hostname, string value, CancellationToken cancellationToken)
    {
        Removed.Add((hostname, value));
        return Task.CompletedTask;
    }

    public Task SetAddressAsync(string hostname, string address, IReadOnlyCollection<string> stale, CancellationToken cancellationToken)
    {
        Addresses.Add((hostname, address, string.Join(' ', stale)));
        return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
    }
}

/// <summary>The Python tests' inline issuers: each test scripts the order.</summary>
internal sealed class ScriptedIssuer(Func<IIssuanceProgress, Task<IssuedCertificate>> issue) : ICertificateIssuer
{
    public int Orders { get; private set; }

    /// <summary>An issuer the job must never reach (Python passes <c>object()</c>).</summary>
    public static ScriptedIssuer Unreachable() =>
        new(_ => throw new InvalidOperationException("The issuer must not be called."));

    /// <summary>Records a challenge, charges the budget, then returns a chain.</summary>
    public static ScriptedIssuer Issuing(string chain = "chain") =>
        new(async progress =>
        {
            await progress.RecordChallengeAsync(TestDevice.CurrentChallenge, CancellationToken.None);
            await progress.ChargeAsync(CancellationToken.None);
            return new IssuedCertificate(chain, TestDevice.Now + 10000, TestDevice.Now + 20000);
        });

    public Task<IssuedCertificate> IssueAsync(string hostname, string csr, IIssuanceProgress progress, CancellationToken cancellationToken)
    {
        Orders++;
        return issue(progress);
    }
}

/// <summary>Records each DNS provider the worker creates, with the credentials it was given.</summary>
internal sealed class RecordingDnsFactory : IDnsProviderFactory
{
    public RecordingDns Dns { get; } = new();

    public List<DnsCredentials> Created { get; } = [];

    public Action? AuthenticationFailed { get; private set; }

    public IDnsProvider Create(DnsCredentials credentials, Action authenticationFailed)
    {
        Created.Add(credentials);
        AuthenticationFailed = authenticationFailed;
        return Dns;
    }
}

/// <summary>Hands out one scripted issuer and records the accounts it was created for.</summary>
internal sealed class RecordingAcmeFactory(ICertificateIssuer issuer) : IAcmeIssuerFactory
{
    public List<AcmeAccount> Accounts { get; } = [];

    public ICertificateIssuer Create(AcmeAccount account, IDnsProvider dns)
    {
        Accounts.Add(account);
        return issuer;
    }
}

/// <summary>A Key Vault stand-in with named secrets; a missing name is <see cref="SecretNotFoundException"/>.</summary>
internal sealed class MemorySecretSource : ISecretSource
{
    public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

    public List<string> Reads { get; } = [];

    public Exception? Failure { get; set; }

    public Task<string> GetSecretAsync(string name, CancellationToken cancellationToken)
    {
        Reads.Add(name);
        if (Failure is not null)
        {
            return Task.FromException<string>(Failure);
        }

        return Values.TryGetValue(name, out var value)
            ? Task.FromResult(value)
            : Task.FromException<string>(new SecretNotFoundException(name));
    }
}
