using System.Text.Json.Nodes;
using Azure.Core;
using Tempo.Certificates.Application;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Worker.Tests;

public sealed class RegistryRestoreStepTests
{
    private const string Name = "device-registry/2027/01/15/20270115T080000Z.json";
    private const string Suffix = "tempo.tinyrobotcompany.io";
    private static readonly OperatorOptions Options = new("worker.host", "tenant", "1001", "2002");

    private readonly Blobs blobs = new();
    private readonly Registry registry = new();

    [Fact]
    public void The_step_needs_the_restore_identitys_storage_token_from_the_restore_environment()
    {
        var step = Step();

        Assert.Equal(("registry-restore", "https://storage.azure.com", "restore-oid"), (step.Name, step.Resource, step.PrincipalId));
        Assert.Equal(new Infrastructure.ApprovalPolicy("tempo-operator-registry-restore", "1001", "2002", "tempo-restore"), step.Policy);
    }

    [Fact]
    [Trait("python", "test_backup.py::test_restore_job_defaults_to_listing_then_dry_run")]
    public async Task Without_a_name_the_ten_newest_backups_are_listed()
    {
        for (var day = 1; day <= 12; day++)
        {
            blobs.Contents[$"device-registry/2027/01/{day:00}/202701{day:00}T080000Z.json"] = [];
        }

        var result = await (await Step().PrepareAsync(new JsonObject { ["backup"] = null }, Credential, Token))(Token);

        var names = result["backups"]!.AsArray().Select(name => (string)name!).ToList();
        Assert.Equal(10, names.Count);
        Assert.Equal(("device-registry/2027/01/03/20270103T080000Z.json", "device-registry/2027/01/12/20270112T080000Z.json"), (names[0], names[^1]));
        Assert.Empty(registry.Added);
    }

    [Fact]
    public async Task A_named_backup_is_a_dry_run_unless_apply_is_true()
    {
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var pem = key.ExportSubjectPublicKeyInfoPem();
        var id = DevicePublicKey.Parse(pem).DeviceId;
        blobs.Contents[Name] = RegistryBackup.Export(
            [new Dictionary<string, object> { ["PartitionKey"] = id, ["RowKey"] = "identity", ["public_key"] = pem, ["enabled"] = true, ["hostname"] = DeviceHostname.For(id, Suffix) }], 1);

        var dry = await (await Step().PrepareAsync(new JsonObject { ["backup"] = Name, ["apply"] = false }, Credential, Token))(Token);
        Assert.Equal("""{"backup":"device-registry/2027/01/15/20270115T080000Z.json","applied":false,"missing":1,"differing":0,"identical":0,"created":0}""", dry.ToJsonString());
        Assert.Empty(registry.Added);

        var applied = await (await Step().PrepareAsync(new JsonObject { ["backup"] = Name, ["apply"] = true }, Credential, Token))(Token);
        Assert.Equal(1, (int)applied["created"]!);
        Assert.Equal(id, Assert.Single(registry.Added));
    }

    [Theory]
    [InlineData("""{"backup":"../device-registry/2027/01/15/20270115T080000Z.json"}""")]
    [InlineData("""{"backup":7}""")]
    [InlineData("""{"backup":null,"apply":"yes"}""")]
    public async Task Invalid_input_is_refused_before_any_storage_call(string body)
    {
        var failure = await Assert.ThrowsAsync<RejectedRequestException>(() => Step().PrepareAsync(JsonNode.Parse(body)!.AsObject(), Credential, Token));

        Assert.Equal("invalid_request", failure.Code);
        Assert.Equal(0, blobs.Listings);
    }

    [Fact]
    public async Task An_unknown_backup_is_not_found_before_the_approval_is_used()
    {
        var failure = await Assert.ThrowsAsync<RejectedRequestException>(() => Step().PrepareAsync(new JsonObject { ["backup"] = Name }, Credential, Token));

        Assert.Equal(("backup_not_found", 404), (failure.Code, failure.Status));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static TokenCredential Credential => Infrastructure.DataPlaneToken.Credential("e30.eyJleHAiOjF9.c2ln");

    private RegistryRestoreStep Step() => new(_ => blobs, _ => registry, Suffix, "restore-oid", Options, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

    private sealed class Blobs : IBackupBlobs
    {
        public SortedDictionary<string, byte[]> Contents { get; } = new(StringComparer.Ordinal);

        public int Listings { get; private set; }

        public Task CreateAsync(string name, byte[] body, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<byte[]> ReadAsync(string name, CancellationToken cancellationToken) => Task.FromResult(Contents[name]);

        public Task<IReadOnlyList<string>> NamesAsync(CancellationToken cancellationToken)
        {
            Listings++;
            return Task.FromResult<IReadOnlyList<string>>([.. Contents.Keys]);
        }
    }

    private sealed class Registry : IRegistryRows
    {
        public List<string> Added { get; } = [];

        public IAsyncEnumerable<IReadOnlyDictionary<string, object>> ListAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<string, object>?> GetAsync(string partitionKey, string rowKey, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, object>?>(null);

        public Task<bool> AddAsync(IReadOnlyDictionary<string, object> row, CancellationToken cancellationToken)
        {
            Added.Add((string)row["PartitionKey"]);
            return Task.FromResult(true);
        }
    }
}
