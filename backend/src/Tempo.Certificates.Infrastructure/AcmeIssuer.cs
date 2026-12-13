using System.Security.Cryptography.X509Certificates;
using Certes;
using Certes.Acme;
using Certes.Acme.Resource;
using Tempo.Certificates.Application;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Infrastructure;

/// <summary>Whether a TXT record with exactly this value is visible in public DNS.</summary>
public interface ITxtProbe
{
    Task<bool> HasValueAsync(string name, string value, CancellationToken cancellationToken);
}

/// <summary>Creates the Let's Encrypt issuer for one worker cycle's account and DNS provider.</summary>
public sealed class AcmeIssuerFactory(HttpClient http, ITxtProbe probe, TimeProvider time) : IAcmeIssuerFactory
{
    internal static readonly Dictionary<string, Uri> Directories = new(StringComparer.Ordinal)
    {
        ["staging"] = new("https://acme-staging-v02.api.letsencrypt.org/directory"),
        ["production"] = new("https://acme-v02.api.letsencrypt.org/directory"),
    };

    public ICertificateIssuer Create(AcmeAccount account, IDnsProvider dns)
    {
        if (!Directories.TryGetValue(account.Environment, out var directory))
        {
            throw new ArgumentException("Unknown ACME environment.", nameof(account));
        }

        // Staging trusts only its published roots; production uses the platform store.
        var roots = account.Environment == "staging"
            ? CertificateChainVerifier.Roots(account.StagingRoots ?? throw new InvalidOperationException("acme_staging_roots_missing"))
            : null;
        return new AcmeIssuer(account, directory, roots, dns, http, probe, time);
    }
}

/// <summary>
/// Port of issuer.py <c>AcmeIssuer</c> on Certes: one DNS-01 order for one
/// device name. The challenge is checkpointed before the TXT record is written,
/// so a restart knows what to clean; the budget is charged only once the CA has
/// validated the name, immediately before finalize.
/// </summary>
internal sealed class AcmeIssuer(
    AcmeAccount account,
    Uri directory,
    X509Certificate2Collection? roots,
    IDnsProvider dns,
    HttpClient http,
    ITxtProbe probe,
    TimeProvider time) : ICertificateIssuer
{
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PropagationLimit = TimeSpan.FromSeconds(150);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ValidationLimit = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan FinalizeLimit = TimeSpan.FromSeconds(90);

    public async Task<IssuedCertificate> IssueAsync(string hostname, string csr, IIssuanceProgress progress, CancellationToken cancellationToken)
    {
        CsrPolicy.Validate(csr, hostname);
        var der = PemBlocks.First(csr, "CERTIFICATE REQUEST", "NEW CERTIFICATE REQUEST")!.Value.Der;
        try
        {
            var context = new AcmeContext(directory, KeyFactory.FromPem(account.KeyPem), new AcmeHttpClient(directory, http));
            // onlyReturnExisting: the CA's kid for this key must be the stored account.
            var found = await context.Account().ConfigureAwait(false);
            if (found.Location?.ToString() != account.Uri)
            {
                throw new InvalidOperationException("acme_account_mismatch");
            }

            var order = await context.NewOrder([hostname]).ConfigureAwait(false);
            var authorizations = (await order.Authorizations().ConfigureAwait(false)).ToList();
            if (authorizations.Count != 1 || (await authorizations[0].Resource().ConfigureAwait(false)).Identifier?.Value != hostname)
            {
                throw new InvalidOperationException("unexpected_acme_identifier");
            }

            var authorization = authorizations[0];
            var challenge = await authorization.Dns().ConfigureAwait(false) ?? throw new InvalidOperationException("unexpected_acme_identifier");
            var value = context.AccountKey.DnsTxt(challenge.Token);
            // Persist before the external mutation: a restart knows exactly what to clean.
            await progress.RecordChallengeAsync(value, cancellationToken).ConfigureAwait(false);
            await dns.PutChallengeAsync(hostname, value, cancellationToken).ConfigureAwait(false);
            await WaitForRecordAsync("_acme-challenge." + hostname, value, cancellationToken).ConfigureAwait(false);
            await challenge.Validate().ConfigureAwait(false);

            await PollAsync(
                async () => (await authorization.Resource().ConfigureAwait(false)).Status switch
                {
                    AuthorizationStatus.Valid => true,
                    AuthorizationStatus.Pending => false,
                    _ => throw new InvalidOperationException("acme_challenge_invalid"),
                },
                ValidationLimit,
                "acme_validation_timeout",
                cancellationToken).ConfigureAwait(false);
            await progress.ChargeAsync(cancellationToken).ConfigureAwait(false);
            // Finalize gets its own full limit: the budget is already charged.
            await order.Finalize(der).ConfigureAwait(false);
            Uri? certificate = null;
            await PollAsync(
                async () =>
                {
                    var resource = await order.Resource().ConfigureAwait(false);
                    certificate = resource.Certificate;
                    return resource.Status switch
                    {
                        OrderStatus.Valid => certificate is not null,
                        OrderStatus.Ready or OrderStatus.Processing => false,
                        _ => throw new InvalidOperationException("acme_order_invalid"),
                    };
                },
                FinalizeLimit,
                "acme_finalize_timeout",
                cancellationToken).ConfigureAwait(false);

            // POST-as-GET keeps the CA's PEM text verbatim; Certes' Download() re-encodes it.
            var signed = await context.Sign(null, certificate!).ConfigureAwait(false);
            var chain = await context.HttpClient.Post<string>(certificate!, signed).ConfigureAwait(false);
            if (chain.Error is not null)
            {
                throw new AcmeRequestException("certificate download failed", chain.Error);
            }

            return CertificateChainVerifier.Verify(chain.Resource, csr, hostname, time.GetUtcNow().ToUnixTimeSeconds(), roots);
        }
        catch (AcmeRequestException failure) when (failure.Error?.Type is { } type)
        {
            throw new AcmeProblemException(type);
        }
    }

    private async Task WaitForRecordAsync(string name, string value, CancellationToken cancellationToken)
    {
        var deadline = time.GetUtcNow() + PropagationLimit;
        while (time.GetUtcNow() < deadline)
        {
            if (await probe.HasValueAsync(name, value, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            await Task.Delay(ProbeInterval, time, cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException("dns_propagation_timeout");
    }

    private async Task PollAsync(Func<Task<bool>> done, TimeSpan limit, string timeout, CancellationToken cancellationToken)
    {
        var deadline = time.GetUtcNow() + limit;
        while (!await done().ConfigureAwait(false))
        {
            if (time.GetUtcNow() >= deadline)
            {
                throw new TimeoutException(timeout);
            }

            await Task.Delay(PollInterval, time, cancellationToken).ConfigureAwait(false);
        }
    }
}
