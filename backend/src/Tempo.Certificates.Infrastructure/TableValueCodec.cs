using System.Globalization;
using Azure.Data.Tables;
using Tempo.Certificates.Application;

namespace Tempo.Certificates.Infrastructure;

/// <summary>
/// The EDM type contract shared with the Python service (design section 3.3).
/// Python's azure-data-tables writes an int as Edm.Int32 when it fits and
/// Edm.Int64 otherwise, and typed filters do not match an Int64 literal
/// against an Int32 property. So integers are read from either type, written
/// as Int32 when they fit, and every filter literal follows the same rule.
/// </summary>
internal static class TableValueCodec
{
    private static readonly (string Name, Func<DeviceRow, long?> Get, Action<DeviceRow, long?> Set)[] Numbers =
    [
        ("attempts", row => row.Attempts, (row, value) => row.Attempts = value),
        ("next_attempt", row => row.NextAttempt, (row, value) => row.NextAttempt = value),
        ("retry_after", row => row.RetryAfter, (row, value) => row.RetryAfter = value),
        ("renew_after", row => row.RenewAfter, (row, value) => row.RenewAfter = value),
        ("expires_at", row => row.ExpiresAt, (row, value) => row.ExpiresAt = value),
        ("request_window", row => row.RequestWindow, (row, value) => row.RequestWindow = value),
        ("request_count", row => row.RequestCount, (row, value) => row.RequestCount = value),
        ("last_request", row => row.LastRequest, (row, value) => row.LastRequest = value),
        ("issue_window", row => row.IssueWindow, (row, value) => row.IssueWindow = value),
        ("issue_count", row => row.IssueCount, (row, value) => row.IssueCount = value),
    ];

    private static readonly (string Name, Func<DeviceRow, string?> Get, Action<DeviceRow, string?> Set)[] Texts =
    [
        ("operation", row => row.Operation, (row, value) => row.Operation = value),
        ("job_id", row => row.JobId, (row, value) => row.JobId = value),
        ("error", row => row.Error, (row, value) => row.Error = value),
        ("csr", row => row.Csr, (row, value) => row.Csr = value),
        ("desired_address", row => row.DesiredAddress, (row, value) => row.DesiredAddress = value),
        ("address", row => row.Address, (row, value) => row.Address = value),
        ("published_addresses", row => row.PublishedAddresses, (row, value) => row.PublishedAddresses = value),
        ("certificate", row => row.Certificate, (row, value) => row.Certificate = value),
        ("lease", row => row.Lease, (row, value) => row.Lease = value),
        ("challenge", row => row.Challenge, (row, value) => row.Challenge = value),
        ("completed_job", row => row.CompletedJob, (row, value) => row.CompletedJob = value),
        ("issue_history", row => row.IssueHistory, (row, value) => row.IssueHistory = value),
    ];

    /// <summary>A lane row from its <c>DeviceState</c> entity (null if not yet written) and its registry identity.</summary>
    public static DeviceRow Read(string identifier, string lane, TableEntity? stored, TableEntity identity)
    {
        var row = new DeviceRow
        {
            Identifier = identifier,
            Lane = lane,
            ETag = stored?.ETag.ToString(),
            PublicKey = Text(identity, "public_key") ?? throw Missing("public_key"),
            Hostname = Text(identity, "hostname") ?? throw Missing("hostname"),
            Enabled = identity.TryGetValue("enabled", out var enabled) && enabled is bool flag ? flag : throw Missing("enabled"),
        };
        if (stored is null)
        {
            return row;
        }

        row.State = Text(stored, "state") ?? "idle";
        foreach (var (name, _, set) in Numbers)
        {
            set(row, Number(stored, name));
        }

        foreach (var (name, _, set) in Texts)
        {
            set(row, Text(stored, name));
        }

        return row;
    }

    /// <summary>The <c>DeviceState</c> entity for a row: absent fields stay absent, registry fields are never written.</summary>
    public static TableEntity Write(DeviceRow row)
    {
        var entity = new TableEntity(row.Identifier, row.Lane) { ["state"] = row.State };
        foreach (var (name, get, _) in Numbers)
        {
            if (get(row) is { } value)
            {
                entity[name] = Value(value);
            }
        }

        foreach (var (name, get, _) in Texts)
        {
            if (get(row) is { } value)
            {
                entity[name] = value;
            }
        }

        return entity;
    }

    /// <summary>Int32 when the value fits, Int64 otherwise, as Python writes it.</summary>
    public static object Value(long value) => value is >= int.MinValue and <= int.MaxValue ? (object)(int)value : value;

    /// <summary>An OData literal of the same EDM type <see cref="Value"/> writes.</summary>
    public static string Literal(long value) =>
        value.ToString(CultureInfo.InvariantCulture) + (value is >= int.MinValue and <= int.MaxValue ? "" : "L");

    /// <summary>An OData string literal.</summary>
    public static string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    public static long? Number(TableEntity entity, string name) =>
        entity.TryGetValue(name, out var value)
            ? value switch
            {
                null => null,
                int number => number,
                long number => number,
                _ => throw new InvalidDataException("Property " + name + " is not an integer."),
            }
            : null;

    public static string? Text(TableEntity entity, string name) =>
        entity.TryGetValue(name, out var value)
            ? value switch
            {
                null => null,
                string text => text,
                _ => throw new InvalidDataException("Property " + name + " is not a string."),
            }
            : null;

    private static InvalidDataException Missing(string name) => new("The device registration has no valid " + name + ".");
}
