namespace Tempo.Certificates.Application;

/// <summary>The two lanes of a device's <c>DeviceState</c> rows (store.py).</summary>
public static class DeviceLane
{
    /// <summary>Certificate jobs and status.</summary>
    public const string Device = "device";

    /// <summary>LAN address jobs, kept apart so a slow ACME order never delays DNS.</summary>
    public const string Dns = "dns";
}

/// <summary>
/// One <c>DeviceState</c> lane row merged with the device's registry identity,
/// as store.py <c>get</c> returns it. <see cref="ETag"/> is null for a row not
/// yet written. Optional fields are null when absent, so a row never gains a
/// property the Python service would not have written. The registry fields
/// (<see cref="PublicKey"/>, <see cref="Hostname"/>, <see cref="Enabled"/>) are
/// never written to <c>DeviceState</c>.
/// </summary>
public sealed record DeviceRow
{
    public required string Identifier { get; init; }

    public required string Lane { get; init; }

    public string? ETag { get; init; }

    public required string PublicKey { get; init; }

    public required string Hostname { get; init; }

    public required bool Enabled { get; init; }

    public string State { get; set; } = "idle";

    public string? Operation { get; set; }

    public long? Attempts { get; set; }

    public long? NextAttempt { get; set; }

    public string? JobId { get; set; }

    public string? Error { get; set; }

    public long? RetryAfter { get; set; }

    public string? Csr { get; set; }

    public string? DesiredAddress { get; set; }

    public string? Address { get; set; }

    /// <summary>
    /// DNS lane: space-separated addresses that may be in the zone besides <see cref="Address"/>,
    /// written before each publish and cleared when an address job completes.
    /// </summary>
    public string? PublishedAddresses { get; set; }

    public string? Certificate { get; set; }

    public long? RenewAfter { get; set; }

    public long? ExpiresAt { get; set; }

    public long? RequestWindow { get; set; }

    public long? RequestCount { get; set; }

    public long? LastRequest { get; set; }

    public string? Lease { get; set; }

    public string? Challenge { get; set; }

    public string? CompletedJob { get; set; }

    public long? IssueWindow { get; set; }

    public long? IssueCount { get; set; }

    /// <summary>Up to four Unix times of recent issuances, separated by spaces (design section 3.5).</summary>
    public string? IssueHistory { get; set; }
}
