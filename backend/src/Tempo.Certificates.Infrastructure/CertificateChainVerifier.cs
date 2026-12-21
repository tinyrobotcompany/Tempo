using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Tempo.Certificates.Application;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Infrastructure;

/// <summary>
/// Port of issuer.py <c>verify_chain</c>: the CA's chain is kept verbatim only if
/// it fits the device buffer, is for the CSR's key and the device name alone,
/// builds to a trusted root as a TLS server certificate, and has a day left.
/// </summary>
public static class CertificateChainVerifier
{
    private const int DeviceBufferBytes = 8192;
    private const long Day = 86400;
    private const string ServerAuth = "1.3.6.1.5.5.7.3.1";

    /// <summary>The staging roots, <see cref="Application.LetsEncryptStagingRoots"/>; production uses the platform store.</summary>
    public static X509Certificate2Collection Roots(string pem)
    {
        var roots = new X509Certificate2Collection();
        try
        {
            roots.ImportFromPem(pem);
        }
        catch (CryptographicException)
        {
            roots.Clear();
        }

        return roots.Count > 0 ? roots : throw new InvalidOperationException("acme_staging_roots_invalid");
    }

    /// <param name="roots">Custom trust anchors, or null for the platform trust store.</param>
    public static IssuedCertificate Verify(string pem, string csrPem, string name, long now, X509Certificate2Collection? roots)
    {
        // Includes all intermediates; leave room for NUL in the device's 8192-byte buffer.
        if (Encoding.UTF8.GetByteCount(pem) is 0 or >= DeviceBufferBytes)
        {
            throw new InvalidOperationException("certificate_size");
        }

        var chain = Load(pem);
        var leaf = chain[0];
        var csr = CsrPolicy.Validate(csrPem, name);
        if (!leaf.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(csr.Key.SubjectPublicKeyInfo))
        {
            throw new InvalidOperationException("certificate_key_mismatch");
        }

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(name);
        if (leaf.Extensions["2.5.29.17"] is not { } names || !names.RawData.AsSpan().SequenceEqual(san.Build().RawData))
        {
            throw new InvalidOperationException("certificate_name_mismatch");
        }

        if (!IsTrustedServerCertificate(chain, now, roots))
        {
            throw new InvalidOperationException("certificate_chain_invalid");
        }

        var start = new DateTimeOffset(leaf.NotBefore.ToUniversalTime()).ToUnixTimeSeconds();
        var end = new DateTimeOffset(leaf.NotAfter.ToUniversalTime()).ToUnixTimeSeconds();
        if (end - now < Day)
        {
            throw new InvalidOperationException("certificate_lifetime");
        }

        // Lifetime-relative renewal also supports shorter-lived CA profiles.
        return new IssuedCertificate(pem, Math.Max(now + 3600, start + ((end - start) / 2)), end);
    }

    private static X509Certificate2Collection Load(string pem)
    {
        var chain = new X509Certificate2Collection();
        try
        {
            chain.ImportFromPem(pem);
        }
        catch (CryptographicException)
        {
            chain.Clear();
        }

        return chain.Count > 0 ? chain : throw new InvalidOperationException("certificate_chain_invalid");
    }

    private static bool IsTrustedServerCertificate(X509Certificate2Collection chain, long now, X509Certificate2Collection? roots)
    {
        var leaf = chain[0];
        // X509Chain treats a certificate without EKU as valid for every purpose, and
        // does not refuse a CA certificate as the leaf, so both are checked here.
        var constraints = leaf.Extensions.OfType<X509BasicConstraintsExtension>().SingleOrDefault();
        var usages = leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>().SingleOrDefault();
        if (constraints is { CertificateAuthority: true } || usages is null
            || !usages.EnhancedKeyUsages.Cast<Oid>().Any(usage => usage.Value == ServerAuth))
        {
            return false;
        }

        using var builder = new X509Chain();
        var policy = builder.ChainPolicy;
        policy.RevocationMode = X509RevocationMode.NoCheck;
        policy.DisableCertificateDownloads = true;
        policy.VerificationTime = DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime;
        policy.VerificationTimeIgnored = false;
        policy.ApplicationPolicy.Add(new Oid(ServerAuth));
        policy.ExtraStore.AddRange(chain.Skip(1).ToArray());
        if (roots is not null)
        {
            policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            policy.CustomTrustStore.AddRange(roots);
        }

        return builder.Build(leaf);
    }
}
