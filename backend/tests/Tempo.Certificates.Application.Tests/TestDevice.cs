using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Application.Tests;

/// <summary>
/// A device key that signs requests exactly as test_service.py's <c>signed</c>
/// does: compact JSON, then ECDSA P-256 over the protocol context and the body.
/// </summary>
internal sealed class TestDevice : IDisposable
{
    public const long Now = 1800000000;
    public const string Suffix = "tempo.tinyrobotcompany.io";

    /// <summary>Well-formed DNS-01 values (43 base64url characters).</summary>
    public static readonly string OrphanChallenge = new('o', 43);

    public static readonly string CurrentChallenge = new('c', 43);

    private readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public TestDevice()
    {
        PublicKeyPem = key.ExportSubjectPublicKeyInfoPem();
        Id = DevicePublicKey.Parse(PublicKeyPem).DeviceId;
        Hostname = DeviceHostname.For(Id, Suffix);
    }

    public string PublicKeyPem { get; }

    public string Id { get; }

    public string Hostname { get; }

    /// <summary>Signs a request for this device id; <paramref name="signer"/> lets another key forge it.</summary>
    public (byte[] Body, string Signature) Signed(
        string action = "status",
        IReadOnlyList<(string Name, object Value)>? fields = null,
        TestDevice? signer = null,
        long issuedAt = Now)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("device_id", Id);
            json.WriteString("action", action);
            json.WriteString("nonce", Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));
            json.WriteNumber("issued_at", issuedAt);
            foreach (var (name, value) in fields ?? [])
            {
                if (value is int number)
                {
                    json.WriteNumber(name, number);
                }
                else
                {
                    json.WriteString(name, (string)value);
                }
            }

            json.WriteEndObject();
        }

        var body = buffer.ToArray();
        return (body, (signer ?? this).Sign([.. DeviceProtocol.SignatureContext, .. body]));
    }

    public string Sign(byte[] data) =>
        Convert.ToBase64String(key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

    /// <summary>A PEM CSR with CN=<paramref name="name"/> and one SAN per entry of <paramref name="names"/>.</summary>
    public static string Csr(string name, params string[] names)
    {
        using var csrKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + name, csrKey, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        foreach (var dnsName in names.Length == 0 ? [name] : names)
        {
            san.AddDnsName(dnsName);
        }

        request.CertificateExtensions.Add(san.Build());
        return request.CreateSigningRequestPem();
    }

    public static string Text(byte[] body) => Encoding.UTF8.GetString(body);

    public void Dispose() => key.Dispose();
}
