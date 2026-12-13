using Azure;
using Azure.Security.KeyVault.Secrets;
using Certes;
using Certes.Acme;
using Tempo.Certificates.Application;

namespace Tempo.Certificates.Infrastructure;

/// <summary>The bootstrap's Let's Encrypt account calls, on Certes.</summary>
public sealed class CertesRegistrar(HttpClient http) : IAcmeRegistrar
{
    public async Task<string> TermsOfServiceAsync(string ca, CancellationToken cancellationToken)
    {
        var directory = AcmeIssuerFactory.Directories[ca];
        return (await new AcmeContext(directory, http: new AcmeHttpClient(directory, http)).TermsOfService().ConfigureAwait(false)).ToString();
    }

    public async Task<(string Uri, bool Created)> RegisterAsync(string ca, string keyPem, string contact, CancellationToken cancellationToken)
    {
        var directory = AcmeIssuerFactory.Directories[ca];
        var context = new AcmeContext(directory, KeyFactory.FromPem(keyPem), new AcmeHttpClient(directory, http));
        try
        {
            try
            {
                return ((await context.Account().ConfigureAwait(false)).Location.ToString(), false);
            }
            catch (AcmeRequestException missing) when (missing.Error?.Type == AcmeProblemException.AccountDoesNotExist)
            {
                return ((await context.NewAccount(["mailto:" + contact], termsOfServiceAgreed: true).ConfigureAwait(false)).Location.ToString(), true);
            }
        }
        catch (AcmeRequestException failure) when (failure.Error?.Type is { } type)
        {
            throw new AcmeProblemException(type);
        }
    }
}

/// <summary>Key Vault with the bootstrap caller's own token; a missing secret reads as null.</summary>
public sealed class KeyVaultBootstrapVault(SecretClient client) : IBootstrapVault
{
    public async Task<string?> GetAsync(string name, CancellationToken cancellationToken)
    {
        try
        {
            return (await client.GetSecretAsync(name, null, cancellationToken).ConfigureAwait(false)).Value.Value;
        }
        catch (RequestFailedException failure) when (failure.Status == 404)
        {
            return null;
        }
    }

    public Task SetAsync(string name, string value, CancellationToken cancellationToken) =>
        client.SetSecretAsync(name, value, cancellationToken);
}
