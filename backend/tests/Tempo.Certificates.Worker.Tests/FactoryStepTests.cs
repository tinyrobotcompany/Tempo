using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Azure.Core;
using Tempo.Certificates.Application;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Worker.Tests;

public sealed class FactoryStepTests
{
    private const long Now = 1_800_000_000;
    private static readonly OperatorOptions Options = new("worker.host", "tenant", "1001", "2002");

    private readonly Registry registry = new();
    private readonly string pem = ECDsa.Create(ECCurve.NamedCurves.nistP256).ExportSubjectPublicKeyInfoPem();

    [Fact]
    public void The_step_needs_the_factory_identitys_storage_token_from_the_factory_environment()
    {
        var step = Step();

        Assert.Equal(("factory", "https://storage.azure.com", "factory-oid"), (step.Name, step.Resource, step.PrincipalId));
        Assert.Equal(new Infrastructure.ApprovalPolicy("tempo-operator-factory", "1001", "2002", "tempo-factory"), step.Policy);
    }

    [Fact]
    [Trait("python", "manufacturing.py::main")]
    public async Task A_device_is_checked_then_registered_and_its_hostname_returned()
    {
        var run = await Step().PrepareAsync(new JsonObject { ["public_key"] = pem, ["serial"] = "TEMPO-0001" }, Credential, Token);
        Assert.Equal(["check"], registry.Calls);

        var result = await run(Token);

        var entry = Assert.Single(registry.Entries);
        Assert.Equal(new JsonObject { ["hostname"] = entry.Hostname }.ToJsonString(), result.ToJsonString());
        Assert.Equal(("TEMPO-0001", Now, pem), (entry.Serial, entry.RegisteredAt, entry.PublicKey));
        Assert.EndsWith(".tempo.tinyrobotcompany.io", entry.Hostname, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"serial":"TEMPO-0001"}""", "invalid_public_key")]
    [InlineData("""{"public_key":7,"serial":"TEMPO-0001"}""", "invalid_public_key")]
    [InlineData("""{"public_key":"PEM"}""", "invalid_serial")]
    public async Task Invalid_input_is_refused_before_any_azure_call(string body, string code)
    {
        var input = JsonNode.Parse(body.Replace("PEM", pem.ReplaceLineEndings("\\n"), StringComparison.Ordinal))!.AsObject();

        var failure = await Assert.ThrowsAsync<RejectedRequestException>(() => Step().PrepareAsync(input, Credential, Token));

        Assert.Equal(code, failure.Code);
        Assert.Empty(registry.Calls);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static TokenCredential Credential => Infrastructure.DataPlaneToken.Credential("e30.eyJleHAiOjF9.c2ln");

    private FactoryStep Step() => new(_ => registry, "tempo.tinyrobotcompany.io", "factory-oid", Options, new Clock());

    private sealed class Registry : IOperatorRegistry
    {
        public List<string> Calls { get; } = [];

        public List<RegistryEntry> Entries { get; } = [];

        public Task CheckAccessAsync(CancellationToken cancellationToken)
        {
            Calls.Add("check");
            return Task.CompletedTask;
        }

        public Task RegisterAsync(RegistryEntry entry, CancellationToken cancellationToken)
        {
            Entries.Add(entry);
            return Task.CompletedTask;
        }
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(Now);
    }
}
