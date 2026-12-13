using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Tempo.Certificates.Infrastructure.Tests;

/// <summary>A throwaway P-256 CA hierarchy and device CSRs, like the Python adapter tests build.</summary>
internal static class TestCertificates
{
    public const long Now = 1_800_000_000;
    public const string Name = "d-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.tempo.tinyrobotcompany.io";

    public static DateTimeOffset At(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds);

    public static X509Certificate2 Root(string name = "test root") =>
        Authority(name, null, ECDsa.Create(ECCurve.NamedCurves.nistP256), pathLength: 1, days: 100);

    public static X509Certificate2 Intermediate(X509Certificate2 root) =>
        Authority("test intermediate", root, ECDsa.Create(ECCurve.NamedCurves.nistP256), pathLength: 0, days: 60);

    public static string Csr(ECDsa key, string name = Name)
    {
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(San(name));
        return request.CreateSigningRequestPem();
    }

    /// <summary>A leaf for <paramref name="key"/>, valid from a minute before <see cref="Now"/> for 30 days.</summary>
    public static X509Certificate2 Leaf(
        X509Certificate2 issuer,
        ECDsa key,
        string name = Name,
        bool serverAuth = true,
        bool authority = false)
    {
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(authority, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | (authority ? X509KeyUsageFlags.KeyCertSign : 0), true));
        if (serverAuth)
        {
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        }

        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(issuer, true, false));
        request.CertificateExtensions.Add(San(name));
        using var signer = issuer.GetECDsaPrivateKey()!;
        return request.Create(issuer.SubjectName, X509SignatureGenerator.CreateForECDsa(signer), At(Now - 60), At(Now + (30 * 86400)), [2]);
    }

    public static string Pem(params X509Certificate2[] certificates) =>
        string.Concat(certificates.Select(certificate => certificate.ExportCertificatePem() + "\n"));

    private static X509Certificate2 Authority(string name, X509Certificate2? issuer, ECDsa key, int pathLength, int days)
    {
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, pathLength, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        if (issuer is null)
        {
            return request.CreateSelfSigned(At(Now - 86400), At(Now + (days * 86400L)));
        }

        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(issuer, true, false));
        using var signer = issuer.GetECDsaPrivateKey()!;
        using var certificate = request.Create(issuer.SubjectName, X509SignatureGenerator.CreateForECDsa(signer), At(Now - 86400), At(Now + (days * 86400L)), [3]);
        return certificate.CopyWithPrivateKey(key);
    }

    private static X509Extension San(string name)
    {
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(name);
        return san.Build();
    }
}
