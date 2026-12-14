using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Application;

/// <summary>Key Vault as the bootstrap step reaches it, with the caller's own token.</summary>
public interface IBootstrapVault
{
    /// <summary>The secret's value, or null if it does not exist.</summary>
    Task<string?> GetAsync(string name, CancellationToken cancellationToken);

    Task SetAsync(string name, string value, CancellationToken cancellationToken);
}

/// <summary>The CA's account endpoints for one directory.</summary>
public interface IAcmeRegistrar
{
    Task<string> TermsOfServiceAsync(string ca, CancellationToken cancellationToken);

    /// <summary>The account for this key, registered if new (RFC 8555 7.3: an existing key returns its account).</summary>
    Task<(string Uri, bool Created)> RegisterAsync(string ca, string keyPem, string contact, CancellationToken cancellationToken);
}

public sealed record BootstrapResult(string Ca, bool Created);

/// <summary>
/// Port of bootstrap.py, idempotent per CA (design 3.4). Nothing is written
/// unless the operator accepted the CA's current terms; the account key is
/// stored before registering, so a retry reuses it; one key serves both CAs;
/// each CA's account URL has its own secret and the legacy one is never rewritten.
/// </summary>
public sealed class CaAccountBootstrap(IBootstrapVault vault, IAcmeRegistrar registrar, ILogger logger)
{
    private const int MaxContactLength = 254;

    public static void Validate(string ca, string contact, DnsCredentials? dns)
    {
        if (CloudIssuer.AccountPrefix(ca) is null
            || contact.Length is 0 or > MaxContactLength || contact.Count(character => character == '@') != 1
            || contact.Any(character => char.IsWhiteSpace(character) || char.IsControl(character))
            || dns is { Key.Length: 0 } or { Secret.Length: 0 })
        {
            throw new RejectedRequestException("invalid_request");
        }
    }

    public async Task<BootstrapResult> RunAsync(string ca, string contact, string acceptedTerms, DnsCredentials? dns, CancellationToken cancellationToken)
    {
        Validate(ca, contact, dns);
        // Stricter than Python, which wrote the DNS credentials before this check.
        if (await registrar.TermsOfServiceAsync(ca, cancellationToken).ConfigureAwait(false) != acceptedTerms)
        {
            throw new RejectedRequestException("terms_not_accepted", 409);
        }

        if (dns is not null)
        {
            await vault.SetAsync(WorkerCycle.DnsCredentialsSecret, JsonSerializer.Serialize(new Dictionary<string, string> { ["key"] = dns.Key, ["secret"] = dns.Secret }), cancellationToken).ConfigureAwait(false);
        }

        var key = await vault.GetAsync(CloudIssuer.AccountKeySecret, cancellationToken).ConfigureAwait(false);
        if (key is null)
        {
            using var rsa = RSA.Create(3072);
            key = rsa.ExportPkcs8PrivateKeyPem();
            await vault.SetAsync(CloudIssuer.AccountKeySecret, key, cancellationToken).ConfigureAwait(false);
        }

        var (uri, created) = await registrar.RegisterAsync(ca, key, contact, cancellationToken).ConfigureAwait(false);
        if (!uri.StartsWith(CloudIssuer.AccountPrefix(ca)!, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The CA returned an account outside its own directory.");
        }

        var name = "acme-account-uri-" + ca;
        if (await vault.GetAsync(name, cancellationToken).ConfigureAwait(false) != uri)
        {
            await vault.SetAsync(name, uri, cancellationToken).ConfigureAwait(false);
        }

        CertificateEvents.CaAccountReady(logger, ca, created ? "true" : "false");
        return new BootstrapResult(ca, created);
    }
}
