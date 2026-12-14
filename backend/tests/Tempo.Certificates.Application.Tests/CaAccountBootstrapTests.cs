using Microsoft.Extensions.Logging;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Application.Tests;

public sealed class CaAccountBootstrapTests
{
    private const string Terms = "https://letsencrypt.org/documents/LE-SA-v1.5-February-24-2025.pdf";
    private const string StagingUri = "https://acme-staging-v02.api.letsencrypt.org/acme/acct/11";
    private const string ProductionUri = "https://acme-v02.api.letsencrypt.org/acme/acct/22";

    private readonly Vault vault = new();
    private readonly Ca ca = new();
    private readonly RecordingLogger logger = new();

    [Fact]
    [Trait("python", "bootstrap.py::main")]
    public async Task A_first_run_creates_and_stores_the_key_before_registering_then_stores_the_uri()
    {
        var result = await Run("staging");

        Assert.Equal(new BootstrapResult("staging", true), result);
        Assert.Equal(["set acme-account-key", "register staging", "set acme-account-uri-staging"], Calls);
        Assert.Equal(StagingUri, vault.Secrets["acme-account-uri-staging"]);
        Assert.StartsWith("-----BEGIN PRIVATE KEY-----", vault.Secrets["acme-account-key"], StringComparison.Ordinal);
        Assert.Equal([(LogLevel.Information, "ca_account_ready ca=staging created=true")], logger.Lines);
    }

    [Fact]
    public async Task A_rerun_reuses_the_key_and_account_and_rewrites_nothing()
    {
        await Run("staging");
        var key = vault.Secrets["acme-account-key"];
        Calls.Clear();

        var result = await Run("staging");

        Assert.Equal(new BootstrapResult("staging", false), result);
        Assert.Equal(["register staging"], Calls);
        Assert.Equal(key, vault.Secrets["acme-account-key"]);
    }

    [Fact]
    public async Task Production_reuses_the_same_key_and_leaves_staging_untouched()
    {
        await Run("staging");
        var key = vault.Secrets["acme-account-key"];
        Calls.Clear();

        await Run("production");

        Assert.Equal(["register production", "set acme-account-uri-production"], Calls);
        Assert.Equal((key, StagingUri, ProductionUri), (ca.KeyFor["production"], vault.Secrets["acme-account-uri-staging"], vault.Secrets["acme-account-uri-production"]));
    }

    [Fact]
    public async Task A_crash_after_the_key_is_stored_reuses_it_on_retry()
    {
        ca.FailNext = true;
        await Assert.ThrowsAsync<TimeoutException>(() => Run("staging"));
        var key = vault.Secrets["acme-account-key"];
        Calls.Clear();

        await Run("staging");

        Assert.Equal(["register staging", "set acme-account-uri-staging"], Calls);
        Assert.Equal(key, ca.KeyFor["staging"]);
    }

    [Fact]
    public async Task The_legacy_uri_is_never_rewritten_and_each_ca_gets_its_own()
    {
        vault.Secrets["acme-account-uri"] = StagingUri;
        vault.Secrets["acme-account-key"] = "existing key";

        await Run("production");
        await Run("staging");

        Assert.Equal(StagingUri, vault.Secrets["acme-account-uri"]);
        Assert.Equal((StagingUri, ProductionUri), (vault.Secrets["acme-account-uri-staging"], vault.Secrets["acme-account-uri-production"]));
        Assert.DoesNotContain("set acme-account-uri", Calls);
    }

    [Fact]
    public async Task Dns_credentials_are_stored_only_after_the_terms_match()
    {
        await Run("staging", dns: new DnsCredentials("key", "secret"));

        Assert.Equal("""{"key":"key","secret":"secret"}""", vault.Secrets["spaceship-credentials"]);
        Assert.Equal("set spaceship-credentials", Calls[0]);
    }

    [Fact]
    public async Task A_terms_mismatch_writes_nothing_at_all()
    {
        var failure = await Assert.ThrowsAsync<RejectedRequestException>(() => Run("staging", terms: "https://letsencrypt.org/old.pdf", dns: new DnsCredentials("key", "secret")));

        Assert.Equal(("terms_not_accepted", 409), (failure.Code, failure.Status));
        Assert.Empty(vault.Secrets);
        Assert.DoesNotContain(Calls, call => call.StartsWith("register", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_account_url_outside_the_cas_prefix_is_never_stored()
    {
        ca.Uris["staging"] = "https://acme-v02.api.letsencrypt.org/acme/acct/11";

        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("staging"));

        Assert.False(vault.Secrets.ContainsKey("acme-account-uri-staging"));
    }

    [Theory]
    [InlineData("test", "ops@example.com")]
    [InlineData("staging", "")]
    [InlineData("staging", "ops example.com")]
    [InlineData("staging", "ops@example.com\nbcc@example.com")]
    public async Task An_unknown_ca_or_unusable_contact_is_refused_before_anything(string name, string contact)
    {
        var failure = await Assert.ThrowsAsync<RejectedRequestException>(() => Run(name, contact: contact));

        Assert.Equal("invalid_request", failure.Code);
        Assert.Empty(Calls);
    }

    [Theory]
    [InlineData("", "secret")]
    [InlineData("key", "")]
    public void Dns_credentials_must_be_two_non_empty_strings(string key, string secret) =>
        Assert.Equal("invalid_request", Assert.Throws<RejectedRequestException>(() => CaAccountBootstrap.Validate("staging", "ops@example.com", new DnsCredentials(key, secret))).Code);

    private List<string> Calls => vault.Calls;

    private Task<BootstrapResult> Run(string name, string contact = "ops@example.com", string terms = Terms, DnsCredentials? dns = null)
    {
        ca.Calls = vault.Calls;
        return new CaAccountBootstrap(vault, ca, logger).RunAsync(name, contact, terms, dns, TestContext.Current.CancellationToken);
    }

    private sealed class Vault : IBootstrapVault
    {
        public Dictionary<string, string> Secrets { get; } = [];

        public List<string> Calls { get; } = [];

        public Task<string?> GetAsync(string name, CancellationToken cancellationToken) => Task.FromResult(Secrets.GetValueOrDefault(name));

        public Task SetAsync(string name, string value, CancellationToken cancellationToken)
        {
            Calls.Add("set " + name);
            Secrets[name] = value;
            return Task.CompletedTask;
        }
    }

    private sealed class Ca : IAcmeRegistrar
    {
        private readonly HashSet<string> registered = [];

        public List<string> Calls { get; set; } = [];

        public Dictionary<string, string> Uris { get; } = new() { ["staging"] = StagingUri, ["production"] = ProductionUri };

        public Dictionary<string, string> KeyFor { get; } = [];

        public bool FailNext { get; set; }

        public Task<string> TermsOfServiceAsync(string ca, CancellationToken cancellationToken) => Task.FromResult(Terms);

        public Task<(string Uri, bool Created)> RegisterAsync(string ca, string keyPem, string contact, CancellationToken cancellationToken)
        {
            Calls.Add("register " + ca);
            if (FailNext)
            {
                FailNext = false;
                throw new TimeoutException();
            }

            KeyFor[ca] = keyPem;
            return Task.FromResult((Uris[ca], registered.Add(ca)));
        }
    }
}
