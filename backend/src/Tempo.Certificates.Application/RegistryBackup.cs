using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Application;

/// <summary><c>DeviceRegistry</c> rows as plain values: string, bool, int (Int32) or long (Int64).</summary>
public interface IRegistryRows
{
    IAsyncEnumerable<IReadOnlyDictionary<string, object>> ListAsync(CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<string, object>?> GetAsync(string partitionKey, string rowKey, CancellationToken cancellationToken);

    /// <summary>Adds the row; false if it already exists. Never updates.</summary>
    Task<bool> AddAsync(IReadOnlyDictionary<string, object> row, CancellationToken cancellationToken);
}

/// <summary>The backup container: create-only blobs.</summary>
public interface IBackupBlobs
{
    /// <summary>Creates the blob; never replaces an existing one.</summary>
    Task CreateAsync(string name, byte[] body, CancellationToken cancellationToken);

    Task<byte[]> ReadAsync(string name, CancellationToken cancellationToken);

    /// <summary>All backup names, oldest first.</summary>
    Task<IReadOnlyList<string>> NamesAsync(CancellationToken cancellationToken);
}

public sealed record RestoreResult(int Missing, int Differing, int Identical, int Created);

/// <summary>
/// Port of #56's backup.py (design 9): the <c>tempo-device-registry-v1</c>
/// document, byte-compatible with Python's <c>json.dumps(sort_keys=True,
/// separators=(",", ":"))</c> for ASCII values, Int64 kept as
/// <c>{"edm":"Edm.Int64","value":N}</c>. Trust comes only from each row's
/// public key: a row whose id or hostname does not derive from it rejects the
/// whole backup. A restore only ever adds missing rows.
/// </summary>
public static partial class RegistryBackup
{
    public const string Format = "tempo-device-registry-v1";
    private const string Int64 = "Edm.Int64";

    private static readonly JsonWriterOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static Regex NamePattern => Name();

    public static string BlobName(long now) =>
        DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime.ToString(@"'device-registry/'yyyy'/'MM'/'dd'/'yyyyMMdd'T'HHmmss'Z.json'", CultureInfo.InvariantCulture);

    public static byte[] Export(IEnumerable<IReadOnlyDictionary<string, object>> rows, long now)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, Compact))
        {
            json.WriteStartObject();
            json.WriteStartArray("entities");
            foreach (var row in rows.OrderBy(row => (string)row["PartitionKey"], StringComparer.Ordinal).ThenBy(row => (string)row["RowKey"], StringComparer.Ordinal))
            {
                json.WriteStartObject();
                foreach (var (key, value) in row.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    json.WritePropertyName(key);
                    WriteValue(json, value);
                }

                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteNumber("exported_at", now);
            json.WriteString("format", Format);
            json.WriteEndObject();
        }

        return buffer.ToArray();
    }

    public static IReadOnlyList<IReadOnlyDictionary<string, object>> Parse(byte[] body, string suffix)
    {
        var rows = Decode(body);
        foreach (var row in rows)
        {
            Check(row, suffix);
        }

        return rows;
    }

    /// <summary>Compares a backup with the registry; with <paramref name="apply"/>, adds only missing rows.</summary>
    public static async Task<RestoreResult> RestoreAsync(IRegistryRows registry, IEnumerable<IReadOnlyDictionary<string, object>> rows, bool apply, CancellationToken cancellationToken)
    {
        int missing = 0, differing = 0, identical = 0, created = 0;
        foreach (var row in rows)
        {
            var current = await registry.GetAsync((string)row["PartitionKey"], (string)row["RowKey"], cancellationToken).ConfigureAwait(false);
            if (current is null)
            {
                missing++;
                // A 409 means it was admitted concurrently: a live row is never overwritten.
                if (apply && await registry.AddAsync(row, cancellationToken).ConfigureAwait(false))
                {
                    created++;
                }

                continue;
            }

            // Existing rows, including later disables, always win over the backup.
            if (row.All(pair => Equals(current.GetValueOrDefault(pair.Key), pair.Value)))
            {
                identical++;
            }
            else
            {
                differing++;
            }
        }

        return new RestoreResult(missing, differing, identical, created);
    }

    private static void WriteValue(Utf8JsonWriter json, object value)
    {
        switch (value)
        {
            case string text:
                json.WriteStringValue(text);
                break;
            case bool flag:
                json.WriteBooleanValue(flag);
                break;
            case int number:
                json.WriteNumberValue(number);
                break;
            case long number:
                json.WriteStartObject();
                json.WriteString("edm", Int64);
                json.WriteNumber("value", number);
                json.WriteEndObject();
                break;
            default:
                throw new InvalidOperationException("The registry holds a value type the backup format cannot keep.");
        }
    }

    private static List<IReadOnlyDictionary<string, object>> Decode(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.String || format.GetString() != Format
                || !root.TryGetProperty("entities", out var entities) || entities.ValueKind != JsonValueKind.Array)
            {
                throw new RejectedRequestException("not_a_registry_backup");
            }

            return [.. entities.EnumerateArray().Select(DecodeRow)];
        }
        catch (Exception failure) when (failure is JsonException or InvalidOperationException or FormatException)
        {
            throw new RejectedRequestException("not_a_registry_backup");
        }
    }

    private static Dictionary<string, object> DecodeRow(JsonElement row)
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var property in row.EnumerateObject())
        {
            values[property.Name] = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString()!,
                JsonValueKind.True or JsonValueKind.False => property.Value.GetBoolean(),
                JsonValueKind.Number => property.Value.GetInt32(),
                JsonValueKind.Object when property.Value.GetProperty("edm").GetString() == Int64 => property.Value.GetProperty("value").GetInt64(),
                _ => throw new RejectedRequestException("not_a_registry_backup"),
            };
        }

        return values;
    }

    private static void Check(IReadOnlyDictionary<string, object> row, string suffix)
    {
        try
        {
            var id = DevicePublicKey.Parse(row.GetValueOrDefault("public_key") as string ?? "").DeviceId;
            if (row.GetValueOrDefault("RowKey") as string == "identity"
                && row.GetValueOrDefault("PartitionKey") as string == id
                && row.GetValueOrDefault("hostname") as string == DeviceHostname.For(id, suffix)
                && row.GetValueOrDefault("enabled") is bool)
            {
                return;
            }
        }
        catch (RejectedRequestException)
        {
        }

        throw new RejectedRequestException("inconsistent_registry_backup");
    }

    [GeneratedRegex(@"^device-registry/[0-9]{4}/[0-9]{2}/[0-9]{2}/[0-9]{8}T[0-9]{6}Z\.json\z", RegexOptions.CultureInvariant)]
    private static partial Regex Name();
}

/// <summary>The daily <c>RegistryBackup</c> export, with the backup identity (read registry, add blobs).</summary>
public sealed class RegistryBackupJob(IRegistryRows registry, IBackupBlobs blobs, TimeProvider time, ILogger logger)
{
    public async Task<(string? Name, int Count)> ExportAsync(CancellationToken cancellationToken)
    {
        try
        {
            var rows = new List<IReadOnlyDictionary<string, object>>();
            await foreach (var row in registry.ListAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(row);
            }

            var now = time.GetUtcNow().ToUnixTimeSeconds();
            var name = RegistryBackup.BlobName(now);
            await blobs.CreateAsync(name, RegistryBackup.Export(rows, now), cancellationToken).ConfigureAwait(false);
            CertificateEvents.RegistryBackupCompleted(logger, rows.Count);
            return (name, rows.Count);
        }
        catch (Exception exception) when (Failures.Caught(exception, cancellationToken))
        {
            // The exception may carry storage URLs: only the event is logged.
            CertificateEvents.RegistryBackupFailed(logger);
            return (null, 0);
        }
    }
}
