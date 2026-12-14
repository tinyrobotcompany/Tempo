using Microsoft.Extensions.Logging;

namespace Tempo.Certificates.Application;

/// <summary>
/// Port of runtime.py <c>CloudIssuer</c>: loads the CA account only when a
/// certificate job needs it, so a CA or vault outage never blocks DNS jobs.
/// Each CA has its own account URI (<c>acme-account-uri-&lt;environment&gt;</c>,
/// design section 3.4); the legacy <c>acme-account-uri</c> is used only if it
/// belongs to this CA. A rejected account is dropped from the cache so the
/// next job reads it again; a rate limit is logged as <c>ca_rate_limited</c>.
/// </summary>
public sealed class CloudIssuer : ICertificateIssuer
{
    public const string AccountKeySecret = "acme-account-key";
    public const string LegacyAccountUriSecret = "acme-account-uri";
    public const string StagingRootsSecret = "acme-staging-roots";

    // Let's Encrypt account URLs are <directory host>/acme/acct/<id>.
    private static readonly Dictionary<string, string> AccountPrefixes = new(StringComparer.Ordinal)
    {
        ["staging"] = "https://acme-staging-v02.api.letsencrypt.org/acme/acct/",
        ["production"] = "https://acme-v02.api.letsencrypt.org/acme/acct/",
    };

    private readonly SecretCache secrets;
    private readonly IAcmeIssuerFactory factory;
    private readonly string environment;
    private readonly IDnsProvider dns;
    private readonly ILogger logger;

    public CloudIssuer(SecretCache secrets, IAcmeIssuerFactory factory, string environment, IDnsProvider dns, ILogger logger)
    {
        if (!AccountPrefixes.ContainsKey(environment))
        {
            throw new ArgumentException("The ACME environment must be staging or production.", nameof(environment));
        }

        this.secrets = secrets;
        this.factory = factory;
        this.environment = environment;
        this.dns = dns;
        this.logger = logger;
    }

    /// <summary>The account URL prefix for a CA, or null for an unknown one.</summary>
    public static string? AccountPrefix(string environment) => AccountPrefixes.GetValueOrDefault(environment);

    private string AccountUriSecret => "acme-account-uri-" + environment;

    public async Task<IssuedCertificate> IssueAsync(string hostname, string csr, IIssuanceProgress progress, CancellationToken cancellationToken)
    {
        var account = await LoadAccountAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await factory.Create(account, dns).IssueAsync(hostname, csr, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (AcmeProblemException problem) when (problem.Type is AcmeProblemException.Unauthorized or AcmeProblemException.AccountDoesNotExist)
        {
            secrets.Invalidate(AccountKeySecret, AccountUriSecret, LegacyAccountUriSecret);
            throw;
        }
        catch (AcmeProblemException problem) when (problem.Type == AcmeProblemException.RateLimited)
        {
            CertificateEvents.CaRateLimited(logger);
            throw;
        }
    }

    private async Task<AcmeAccount> LoadAccountAsync(CancellationToken cancellationToken)
    {
        var key = await secrets.GetSecretAsync(AccountKeySecret, cancellationToken).ConfigureAwait(false);
        string uri;
        try
        {
            uri = await secrets.GetSecretAsync(AccountUriSecret, cancellationToken).ConfigureAwait(false);
        }
        catch (SecretNotFoundException)
        {
            uri = await secrets.GetSecretAsync(LegacyAccountUriSecret, cancellationToken).ConfigureAwait(false);
        }

        if (!uri.StartsWith(AccountPrefixes[environment], StringComparison.Ordinal))
        {
            throw new InvalidOperationException("No ACME account is configured for the " + environment + " CA.");
        }

        var roots = environment == "staging"
            ? await secrets.GetSecretAsync(StagingRootsSecret, cancellationToken).ConfigureAwait(false)
            : null;
        return new AcmeAccount(environment, key, uri, roots);
    }
}
