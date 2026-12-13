using Azure;
using Azure.Security.KeyVault.Secrets;
using Tempo.Certificates.Application;

namespace Tempo.Certificates.Infrastructure.Tests;

public sealed class KeyVaultSecretSourceTests
{
    [Fact]
    public async Task A_secret_is_read_by_name()
    {
        var vault = new Vault { ["spaceship-credentials"] = "value" };

        Assert.Equal("value", await new KeyVaultSecretSource(vault).GetSecretAsync("spaceship-credentials", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_missing_secret_is_secret_not_found_and_other_failures_pass_through()
    {
        var source = new KeyVaultSecretSource(new Vault());

        var missing = await Assert.ThrowsAsync<SecretNotFoundException>(() => source.GetSecretAsync("acme-account-uri-staging", TestContext.Current.CancellationToken));
        Assert.Equal("acme-account-uri-staging", missing.Name);
        await Assert.ThrowsAsync<RequestFailedException>(() => source.GetSecretAsync("unavailable", TestContext.Current.CancellationToken));
    }

    /// <summary>A <see cref="SecretClient"/> answering from a dictionary; "unavailable" fails with 503.</summary>
    private sealed class Vault : SecretClient, System.Collections.IEnumerable
    {
        private readonly Dictionary<string, string> values = [];

        public string this[string name]
        {
            set => values[name] = value;
        }

        public override Task<Response<KeyVaultSecret>> GetSecretAsync(string name, string? version = null, CancellationToken cancellationToken = default)
        {
            if (name == "unavailable")
            {
                throw new RequestFailedException(503, "unavailable");
            }

            return values.TryGetValue(name, out var value)
                ? Task.FromResult(Response.FromValue(new KeyVaultSecret(name, value), null!))
                : throw new RequestFailedException(404, "SecretNotFound");
        }

        public System.Collections.IEnumerator GetEnumerator() => values.GetEnumerator();
    }
}
