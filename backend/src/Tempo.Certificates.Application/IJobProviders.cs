namespace Tempo.Certificates.Application;

/// <summary>The device's DNS records, scoped to the device namespace (dns.py <c>Spaceship</c>).</summary>
public interface IDnsProvider
{
    /// <summary>Publishes the DNS-01 TXT value at <c>_acme-challenge.&lt;hostname&gt;</c>.</summary>
    Task PutChallengeAsync(string hostname, string value, CancellationToken cancellationToken);

    Task RemoveChallengeAsync(string hostname, string value, CancellationToken cancellationToken);

    /// <summary>Points the device's A record at <paramref name="address"/>, then deletes every <paramref name="stale"/> address this service may have published.</summary>
    Task SetAddressAsync(string hostname, string address, IReadOnlyCollection<string> stale, CancellationToken cancellationToken);
}

/// <summary>Issues a certificate for a validated CSR through ACME DNS-01 (issuer.py <c>AcmeIssuer</c>).</summary>
public interface ICertificateIssuer
{
    Task<IssuedCertificate> IssueAsync(string hostname, string csr, IIssuanceProgress progress, CancellationToken cancellationToken);
}

/// <summary>Durable steps the issuer must take at fixed points of an order.</summary>
public interface IIssuanceProgress
{
    /// <summary>Records the DNS-01 value before it is published, so a restart knows exactly what to clean.</summary>
    Task RecordChallengeAsync(string value, CancellationToken cancellationToken);

    /// <summary>
    /// Renews the job lease, then charges the issuance budget immediately before
    /// finalize, which is where
    /// Let's Encrypt counts a certificate. Throws <see cref="IssuanceBudgetReachedException"/>
    /// if the budget is spent; the order must then not be finalized.
    /// </summary>
    Task ChargeAsync(CancellationToken cancellationToken);
}

/// <summary>A verified chain with its expiry and the time a device should renew it.</summary>
public sealed record IssuedCertificate(string Certificate, long RenewAfter, long ExpiresAt);

/// <summary>The device or fleet issuance budget is spent until <see cref="RetryAfter"/>.</summary>
public sealed class IssuanceBudgetReachedException(string scope, long retryAfter)
    : Exception("issuance_budget_reached scope=" + scope)
{
    /// <summary><c>device</c> or <c>fleet</c>.</summary>
    public string Scope { get; } = scope;

    public long RetryAfter { get; } = retryAfter;
}
