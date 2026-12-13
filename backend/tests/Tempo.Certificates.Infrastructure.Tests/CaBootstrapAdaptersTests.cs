using System.Security.Cryptography;
using Azure;
using Azure.Security.KeyVault.Secrets;

namespace Tempo.Certificates.Infrastructure.Tests;

public sealed class CaBootstrapAdaptersTests
{
    private static readonly RSA AccountKey = RSA.Create(3072);

    private readonly FakeAcme acme = new(AccountKey, "https://acme-staging-v02.api.letsencrypt.org");

    [Fact]
    public async Task The_terms_come_from_the_cas_directory()
    {
        Assert.Equal(FakeAcme.Terms, await Registrar().TermsOfServiceAsync("staging", Token));
    }

    [Fact]
    public async Task An_existing_key_reuses_its_account_without_registering()
    {
        var (uri, created) = await Registrar().RegisterAsync("staging", AccountKey.ExportPkcs8PrivateKeyPem(), "ops@example.com", Token);

        Assert.Equal((acme.AccountUri, false), (uri, created));
        Assert.Null(acme.Contact);
    }

    [Fact]
    public async Task A_new_key_is_registered_with_the_terms_agreed_and_a_mailto_contact()
    {
        acme.Registered = false;

        var (uri, created) = await Registrar().RegisterAsync("staging", AccountKey.ExportPkcs8PrivateKeyPem(), "ops@example.com", Token);

        Assert.Equal((acme.AccountUri, true, "mailto:ops@example.com"), (uri, created, acme.Contact));
    }

    [Fact]
    public async Task Other_ca_problems_pass_through_with_their_type()
    {
        acme.AccountProblem = Application.AcmeProblemException.Unauthorized;

        var failure = await Assert.ThrowsAsync<Application.AcmeProblemException>(() => Registrar().RegisterAsync("staging", AccountKey.ExportPkcs8PrivateKeyPem(), "ops@example.com", Token));

        Assert.Equal(Application.AcmeProblemException.Unauthorized, failure.Type);
    }

    [Fact]
    public async Task The_vault_reads_missing_secrets_as_null_and_writes_values()
    {
        var client = new Vault();
        var vault = new KeyVaultBootstrapVault(client);

        Assert.Null(await vault.GetAsync("acme-account-key", Token));
        await vault.SetAsync("acme-account-key", "pem", Token);
        Assert.Equal("pem", await vault.GetAsync("acme-account-key", Token));
        await Assert.ThrowsAsync<RequestFailedException>(() => vault.GetAsync("forbidden", Token));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private CertesRegistrar Registrar() => new(new HttpClient(acme));

    private sealed class Vault : SecretClient
    {
        private readonly Dictionary<string, string> values = [];

        public override Task<Response<KeyVaultSecret>> GetSecretAsync(string name, string? version = null, CancellationToken cancellationToken = default) =>
            name == "forbidden" ? throw new RequestFailedException(403, "forbidden")
            : values.TryGetValue(name, out var value) ? Task.FromResult(Response.FromValue(new KeyVaultSecret(name, value), null!))
            : throw new RequestFailedException(404, "SecretNotFound");

        public override Task<Response<KeyVaultSecret>> SetSecretAsync(string name, string value, CancellationToken cancellationToken = default)
        {
            values[name] = value;
            return Task.FromResult(Response.FromValue(new KeyVaultSecret(name, value), null!));
        }
    }
}
