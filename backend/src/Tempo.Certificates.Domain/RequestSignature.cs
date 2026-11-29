using System.Numerics;
using System.Security.Cryptography;

namespace Tempo.Certificates.Domain;

/// <summary>
/// Port of protocol.authenticate: freshness first, then the signature header
/// (at most 104 characters, strict base64), then the registered key, then the
/// ECDSA P-256 / SHA-256 DER signature over the context followed by the exact body.
/// </summary>
public static class RequestSignature
{
    public static void Authenticate(DeviceRequest request, ReadOnlySpan<byte> body, string signature, string registeredPem, long now) =>
        Authenticate(request.IssuedAt, body, signature, registeredPem, now);

    public static void Authenticate(BigInteger issuedAt, ReadOnlySpan<byte> body, string signature, string registeredPem, long now)
    {
        if (BigInteger.Abs(now - issuedAt) > DeviceProtocol.MaxClockSkewSeconds)
        {
            throw new RejectedRequestException("stale_request", 401);
        }

        if (signature.Length > 104 || !StrictBase64.TryDecode(signature, out var der))
        {
            throw Invalid();
        }

        var key = DevicePublicKey.Parse(registeredPem);
        if (!key.Verify([.. DeviceProtocol.SignatureContext, .. body], der, HashAlgorithmName.SHA256))
        {
            throw Invalid();
        }
    }

    private static RejectedRequestException Invalid() => new("invalid_signature", 401);
}
