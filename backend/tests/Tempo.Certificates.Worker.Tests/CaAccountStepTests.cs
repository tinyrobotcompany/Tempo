using System.Text.Json.Nodes;
using Azure.Core;
using Tempo.Certificates.Application;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Worker.Tests;

public sealed class CaAccountStepTests
{
    private const string Terms = "https://letsencrypt.org/documents/LE-SA-v1.5-February-24-2025.pdf";
    private static readonly OperatorOptions Options = new("worker.host", "tenant", "1001", "2002");

    private readonly Vault vault = new();
    private readonly Registrar registrar = new();
    private readonly RecordingLogger logger = new();

    [Fact]
    public void The_step_needs_the_bootstrap_identitys_vault_token_from_the_bootstrap_environment()
    {
        var step = Step();

        Assert.Equal(("ca-account", "https://vault.azure.net", "bootstrap-oid"), (step.Name, step.Resource, step.PrincipalId));
        Assert.Equal(new Infrastructure.ApprovalPolicy("tempo-operator-ca-account", "1001", "2002", "tempo-ca-bootstrap"), step.Policy);
    }

    [Fact]
    [Trait("python", "bootstrap.py::main")]
    public async Task The_vault_is_read_first_then_the_account_bootstrapped()
    {
        var input = Input();
        input["dns_credentials"] = new JsonObject { ["key"] = "k", ["secret"] = "s" };

        var run = await Step().PrepareAsync(input, Credential, Token);
        Assert.Equal(["get acme-account-key"], vault.Calls);

        var result = await run(Token);

        Assert.Equal("""{"ca":"staging","created":true}""", result.ToJsonString());
        Assert.Contains("set spaceship-credentials", vault.Calls);
        Assert.Equal("https://acme-staging-v02.api.letsencrypt.org/acme/acct/1", vault.Secrets["acme-account-uri-staging"]);
    }

    [Theory]
    [InlineData("ca", 7)]
    [InlineData("contact", null)]
    [InlineData("accepted_terms", null)]
    [InlineData("dns_credentials", "text")]
    [InlineData("ca", "test")]
    public async Task Invalid_input_is_refused_before_any_vault_call(string field, object? value)
    {
        var input = Input();
        input[field] = value is null ? null : JsonValue.Create(value);

        var failure = await Assert.ThrowsAsync<RejectedRequestException>(() => Step().PrepareAsync(input, Credential, Token));

        Assert.Equal("invalid_request", failure.Code);
        Assert.Empty(vault.Calls);
    }

    [Theory]
    [InlineData("""{"key":"k"}""")]
    [InlineData("""{"key":"k","secret":"s","extra":"x"}""")]
    [InlineData("""{"key":1,"secret":"s"}""")]
    public async Task Dns_credentials_must_be_exactly_a_key_and_a_secret(string credentials)
    {
        var input = Input();
        input["dns_credentials"] = JsonNode.Parse(credentials);

        Assert.Equal("invalid_request", (await Assert.ThrowsAsync<RejectedRequestException>(() => Step().PrepareAsync(input, Credential, Token))).Code);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static TokenCredential Credential => Infrastructure.DataPlaneToken.Credential("e30.eyJleHAiOjF9.c2ln");

    private static JsonObject Input() => new() { ["ca"] = "staging", ["contact"] = "ops@example.com", ["accepted_terms"] = Terms };

    private CaAccountStep Step() => new(_ => vault, registrar, "bootstrap-oid", Options, logger);

    private sealed class Vault : IBootstrapVault
    {
        public Dictionary<string, string> Secrets { get; } = [];

        public List<string> Calls { get; } = [];

        public Task<string?> GetAsync(string name, CancellationToken cancellationToken)
        {
            Calls.Add("get " + name);
            return Task.FromResult(Secrets.GetValueOrDefault(name));
        }

        public Task SetAsync(string name, string value, CancellationToken cancellationToken)
        {
            Calls.Add("set " + name);
            Secrets[name] = value;
            return Task.CompletedTask;
        }
    }

    private sealed class Registrar : IAcmeRegistrar
    {
        public Task<string> TermsOfServiceAsync(string ca, CancellationToken cancellationToken) => Task.FromResult(Terms);

        public Task<(string Uri, bool Created)> RegisterAsync(string ca, string keyPem, string contact, CancellationToken cancellationToken) =>
            Task.FromResult(("https://acme-staging-v02.api.letsencrypt.org/acme/acct/1", true));
    }

    private sealed class RecordingLogger : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => false;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
        }
    }
}
