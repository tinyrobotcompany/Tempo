using Azure;
using Azure.Security.KeyVault.Secrets;
using Tempo.Certificates.Application;

namespace Tempo.Certificates.Infrastructure;

/// <summary>Reads the worker's secrets from Key Vault; a missing secret is <see cref="SecretNotFoundException"/>.</summary>
public sealed class KeyVaultSecretSource(SecretClient client) : ISecretSource
{
    public async Task<string> GetSecretAsync(string name, CancellationToken cancellationToken)
    {
        try
        {
            var secret = await client.GetSecretAsync(name, null, cancellationToken).ConfigureAwait(false);
            return secret.Value.Value;
        }
        catch (RequestFailedException failure) when (failure.Status == 404)
        {
            throw new SecretNotFoundException(name);
        }
    }
}
