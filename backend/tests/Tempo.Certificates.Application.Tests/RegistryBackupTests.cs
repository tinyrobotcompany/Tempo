using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Application.Tests;

public sealed class RegistryBackupTests
{
    private const long Now = 1_800_000_000;

    private static readonly byte[] PythonFixture = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "registry-backup-v1.json"));

    private readonly RecordingLogger logger = new();

    [Fact]
    [Trait("python", "test_backup.py::test_export_is_deterministic_typed_and_named_by_utc_time")]
    public async Task Export_is_deterministic_typed_and_named_by_utc_time()
    {
        using var first = new TestDevice();
        using var second = new TestDevice();
        var blobs = new Blobs();

        var (name, count) = await new RegistryBackupJob(new Registry([Identity(first), Identity(second, enabled: false)]), blobs, new Clock(), logger).ExportAsync(Token);

        Assert.Equal(("device-registry/2027/01/15/20270115T080000Z.json", 2), (name, count));
        Assert.Matches(RegistryBackup.NamePattern, name!);
        var document = JsonNode.Parse(blobs.Contents[name!])!.AsObject();
        Assert.Equal(("tempo-device-registry-v1", Now), ((string)document["format"]!, (long)document["exported_at"]!));
        Assert.Equal(new[] { first.Id, second.Id }.Order(StringComparer.Ordinal), document["entities"]!.AsArray().Select(row => (string)row!["PartitionKey"]!));
        Assert.Equal("""{"edm":"Edm.Int64","value":1800000000}""", document["entities"]![0]!["registered_at"]!.ToJsonString());
        Assert.DoesNotContain("private", Encoding.UTF8.GetString(blobs.Contents[name!]), StringComparison.OrdinalIgnoreCase);
        Assert.Equal([(LogLevel.Information, "registry_backup_completed entities=2")], logger.Lines);
    }

    [Fact]
    public void A_python_backup_restores_and_dotnet_writes_it_back_byte_for_byte()
    {
        var rows = RegistryBackup.Parse(PythonFixture, TestDevice.Suffix);

        Assert.Equal(2, rows.Count);
        Assert.Equal(1_800_000_000L, rows[0]["registered_at"]);
        Assert.Equal(false, rows[1]["enabled"]);
        Assert.Equal(PythonFixture, RegistryBackup.Export(rows, 1_800_000_200));
    }

    [Fact]
    [Trait("python", "test_backup.py::test_round_trip_restores_only_missing_rows_and_never_overwrites")]
    public async Task A_round_trip_restores_only_missing_rows_and_never_overwrites()
    {
        using var kept = new TestDevice();
        using var lost = new TestDevice();
        using var disabledLater = new TestDevice();
        var rows = RegistryBackup.Parse(RegistryBackup.Export([Identity(kept), Identity(lost), Identity(disabledLater)], Now), TestDevice.Suffix);
        var disabled = Identity(disabledLater);
        disabled["enabled"] = false;
        var live = new Registry([Identity(kept), disabled]);

        Assert.Equal(new RestoreResult(1, 1, 1, 0), await RegistryBackup.RestoreAsync(live, rows, apply: false, Token));
        Assert.Equal(2, live.Rows.Count);
        Assert.Equal(new RestoreResult(1, 1, 1, 1), await RegistryBackup.RestoreAsync(live, rows, apply: true, Token));
        Assert.Equal(Identity(lost), live.Rows[lost.Id]);
        Assert.Equal(false, live.Rows[disabledLater.Id]["enabled"]);
        Assert.Equal(0, (await RegistryBackup.RestoreAsync(live, rows, apply: true, Token)).Created);
    }

    [Fact]
    [Trait("python", "test_backup.py::test_concurrent_admission_during_restore_is_not_overwritten")]
    public async Task A_concurrent_admission_during_restore_is_not_overwritten()
    {
        using var device = new TestDevice();
        var live = new Registry([]) { AddsConflict = true };

        Assert.Equal(new RestoreResult(1, 0, 0, 0), await RegistryBackup.RestoreAsync(live, [Identity(device)], apply: true, Token));
    }

    [Theory]
    [Trait("python", "test_backup.py::test_backup_that_does_not_derive_from_public_keys_is_rejected")]
    [InlineData("PartitionKey", "00000000000000000000000000000000")]
    [InlineData("hostname", "d-00000000000000000000000000000000.tempo.tinyrobotcompany.io")]
    [InlineData("RowKey", "device")]
    [InlineData("enabled", "yes")]
    [InlineData("public_key", "-----BEGIN PUBLIC KEY-----\nAAAA\n-----END PUBLIC KEY-----\n")]
    public void A_backup_that_does_not_derive_from_its_public_keys_is_rejected_whole(string field, string value)
    {
        var document = JsonNode.Parse(PythonFixture)!.AsObject();
        document["entities"]![1]![field] = value;

        var failure = Assert.Throws<RejectedRequestException>(() => RegistryBackup.Parse(Encoding.UTF8.GetBytes(document.ToJsonString()), TestDevice.Suffix));

        Assert.Equal("inconsistent_registry_backup", failure.Code);
    }

    [Theory]
    [InlineData("""{"format":"other","entities":[]}""")]
    [InlineData("""{"format":"tempo-device-registry-v1"}""")]
    [InlineData("""{"format":"tempo-device-registry-v1","entities":[{"PartitionKey":{"edm":"Edm.Guid","value":"x"}}]}""")]
    [InlineData("""{"format":"tempo-device-registry-v1","entities":[7]}""")]
    [InlineData("[]")]
    [InlineData("not json")]
    public void Anything_but_a_registry_backup_is_rejected(string body) =>
        Assert.Equal("not_a_registry_backup", Assert.Throws<RejectedRequestException>(() => RegistryBackup.Parse(Encoding.UTF8.GetBytes(body), TestDevice.Suffix)).Code);

    [Fact]
    [Trait("python", "test_backup.py::test_export_job_logs_success_count_and_redacted_failure")]
    public async Task A_failed_export_logs_only_the_event_and_rethrows_nothing()
    {
        using var device = new TestDevice();
        var blobs = new Blobs { Failure = new InvalidOperationException("https://secret.example/sig=abc") };

        var result = await new RegistryBackupJob(new Registry([Identity(device)]), blobs, new Clock(), logger).ExportAsync(Token);

        Assert.Null(result.Name);
        Assert.Equal([(LogLevel.Warning, "registry_backup_failed")], logger.Lines);
    }

    [Fact]
    public void An_unknown_table_type_fails_the_export_instead_of_losing_it() =>
        Assert.Throws<InvalidOperationException>(() => RegistryBackup.Export([new Dictionary<string, object> { ["PartitionKey"] = "p", ["RowKey"] = "r", ["when"] = DateTimeOffset.UnixEpoch }], Now));

    [Theory]
    [InlineData("device-registry/2027/01/15/20270115T080000Z.json", true)]
    [InlineData("device-registry/2027/01/15/20270115T080000Z.json.bak", false)]
    [InlineData("../device-registry/2027/01/15/20270115T080000Z.json", false)]
    [InlineData("device-registry/27/01/15/20270115T080000Z.json", false)]
    public void Only_backup_names_match(string name, bool valid) => Assert.Equal(valid, RegistryBackup.NamePattern.IsMatch(name));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Dictionary<string, object> Identity(TestDevice device, bool enabled = true) => new()
    {
        ["PartitionKey"] = device.Id,
        ["RowKey"] = "identity",
        ["public_key"] = device.PublicKeyPem,
        ["enabled"] = enabled,
        ["hostname"] = device.Hostname,
        ["serial"] = "S1",
        ["registered_at"] = Now,
    };

    private sealed class Registry(IEnumerable<Dictionary<string, object>> rows) : IRegistryRows
    {
        public Dictionary<string, Dictionary<string, object>> Rows { get; } = rows.ToDictionary(row => (string)row["PartitionKey"], row => new Dictionary<string, object>(row));

        public bool AddsConflict { get; init; }

        public async IAsyncEnumerable<IReadOnlyDictionary<string, object>> ListAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            foreach (var row in Rows.Values.Reverse())
            {
                yield return new Dictionary<string, object>(row);
            }
        }

        public Task<IReadOnlyDictionary<string, object>?> GetAsync(string partitionKey, string rowKey, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, object>?>(Rows.TryGetValue(partitionKey, out var row) ? new Dictionary<string, object>(row) : null);

        public Task<bool> AddAsync(IReadOnlyDictionary<string, object> row, CancellationToken cancellationToken) =>
            Task.FromResult(!AddsConflict && Rows.TryAdd((string)row["PartitionKey"], new Dictionary<string, object>(row)));
    }

    private sealed class Blobs : IBackupBlobs
    {
        public Dictionary<string, byte[]> Contents { get; } = [];

        public Exception? Failure { get; init; }

        public Task CreateAsync(string name, byte[] body, CancellationToken cancellationToken)
        {
            if (Failure is not null)
            {
                throw Failure;
            }

            Contents.Add(name, body);
            return Task.CompletedTask;
        }

        public Task<byte[]> ReadAsync(string name, CancellationToken cancellationToken) => Task.FromResult(Contents[name]);

        public Task<IReadOnlyList<string>> NamesAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>([.. Contents.Keys.Order(StringComparer.Ordinal)]);
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(Now);
    }
}
