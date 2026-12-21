using Microsoft.Extensions.Logging;

namespace Tempo.Certificates.Application.Tests;

public sealed class CloudIssuerTests
{
    private const string Staging = "https://acme-staging-v02.api.letsencrypt.org/acme/acct/1";
    private const string Production = "https://acme-v02.api.letsencrypt.org/acme/acct/2";

    private readonly TestClock clock = new();
    private readonly RecordingLogger logger = new();
    private readonly MemorySecretSource vault = new();
    private readonly RecordingDns dns = new();

    public CloudIssuerTests()
    {
        vault.Values["acme-account-key"] = "key";
    }

    [Theory]
    [InlineData(AcmeProblemException.Unauthorized, true)]
    [InlineData(AcmeProblemException.AccountDoesNotExist, true)]
    [InlineData(AcmeProblemException.RateLimited, false)]
    [Trait("python", "test_secret_cache.py::test_acme_auth_failure_refreshes_account_without_duplicate_order")]
    public async Task A_rejected_account_is_reread_next_time_without_a_duplicate_order(string type, bool invalidated)
    {
        vault.Values["acme-account-uri-production"] = Production;
        var issuer = new ScriptedIssuer(_ => throw new AcmeProblemException(type));
        var cloud = Cloud(issuer, "production");

        await Assert.ThrowsAsync<AcmeProblemException>(() => Issue(cloud));
        Assert.Equal(1, issuer.Orders);
        await Assert.ThrowsAsync<AcmeProblemException>(() => Issue(cloud));

        Assert.Equal(invalidated ? 2 : 1, vault.Reads.Count(name => name == "acme-account-key"));
        Assert.Equal(
            invalidated ? [] : [(LogLevel.Warning, "ca_rate_limited"), (LogLevel.Warning, "ca_rate_limited")],
            logger.Lines);
    }

    // No secret holds the staging roots: they are public and built in (first live run after C4, 2026-12-21).
    [Fact]
    public async Task Staging_trusts_the_built_in_staging_roots_without_reading_a_secret()
    {
        vault.Values["acme-account-uri-staging"] = Staging;
        var factory = new RecordingAcmeFactory(ScriptedIssuer.Issuing());

        await Issue(new CloudIssuer(new SecretCache(vault, clock), factory, "staging", dns, logger));

        Assert.Equal([new AcmeAccount("staging", "key", Staging, LetsEncryptStagingRoots.Pem)], factory.Accounts);
        Assert.Equal(["acme-account-key", "acme-account-uri-staging"], vault.Reads);
    }

    [Fact]
    public async Task Production_uses_its_own_account_and_no_staging_roots()
    {
        vault.Values["acme-account-uri-staging"] = Staging;
        vault.Values["acme-account-uri-production"] = Production;
        var factory = new RecordingAcmeFactory(ScriptedIssuer.Issuing());

        await Issue(new CloudIssuer(new SecretCache(vault, clock), factory, "production", dns, logger));

        Assert.Equal([new AcmeAccount("production", "key", Production, null)], factory.Accounts);
        Assert.DoesNotContain("acme-staging-roots", vault.Reads);
    }

    [Fact]
    public async Task A_legacy_uri_serves_only_the_ca_it_belongs_to()
    {
        vault.Values["acme-account-uri"] = Staging;
        var factory = new RecordingAcmeFactory(ScriptedIssuer.Issuing());

        await Issue(new CloudIssuer(new SecretCache(vault, clock), factory, "staging", dns, logger));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Issue(new CloudIssuer(new SecretCache(vault, clock), factory, "production", dns, logger)));

        Assert.Equal([new AcmeAccount("staging", "key", Staging, LetsEncryptStagingRoots.Pem)], factory.Accounts);
    }

    [Theory]
    [InlineData("https://acme-staging-v02.api.letsencrypt.org/acct/1")]
    [InlineData("https://acme-v02.api.letsencrypt.org/acme/acct/1")]
    public async Task An_account_uri_outside_the_cas_account_path_is_refused(string uri)
    {
        vault.Values["acme-account-uri-staging"] = uri;
        var issuer = ScriptedIssuer.Issuing();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Issue(Cloud(issuer, "staging")));
        Assert.Equal(0, issuer.Orders);
    }

    [Fact]
    public void The_environment_is_staging_or_production() =>
        Assert.Throws<ArgumentException>(() => Cloud(ScriptedIssuer.Issuing(), "test"));

    private CloudIssuer Cloud(ScriptedIssuer issuer, string environment) =>
        new(new SecretCache(vault, clock), new RecordingAcmeFactory(issuer), environment, dns, logger);

    private static Task<IssuedCertificate> Issue(ICertificateIssuer issuer) =>
        issuer.IssueAsync("name", "csr", new NoProgress(), TestContext.Current.CancellationToken);

    private sealed class NoProgress : IIssuanceProgress
    {
        public Task RecordChallengeAsync(string value, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task ChargeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
