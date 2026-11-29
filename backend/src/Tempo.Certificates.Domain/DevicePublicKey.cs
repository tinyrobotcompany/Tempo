using System.Formats.Asn1;
using System.Numerics;
using System.Security.Cryptography;

namespace Tempo.Certificates.Domain;

/// <summary>
/// A P-256 public key from a SubjectPublicKeyInfo. Accepts uncompressed,
/// compressed and hybrid points, as Python <c>cryptography</c> (OpenSSL) does, and
/// derives the device id from the canonical uncompressed encoding
/// (protocol.public_key and protocol.device_id).
/// </summary>
public sealed class DevicePublicKey
{
    private const string EcPublicKey = "1.2.840.10045.2.1";
    private const string Prime256V1 = "1.2.840.10045.3.1.7";

    private static readonly BigInteger P = BigInteger.Parse("0ffffffff00000001000000000000000000000000ffffffffffffffffffffffff", System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
    private static readonly BigInteger B = BigInteger.Parse("05ac635d8aa3a93e7b3ebbd55769886bc651d06b0cc53b0f63bce3c3e27d2604b", System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
    private static readonly byte[] SpkiPrefix = Convert.FromHexString("3059301306072a8648ce3d020106082a8648ce3d030107034200");

    private DevicePublicKey(byte[] x, byte[] y)
    {
        X = x;
        Y = y;
        SubjectPublicKeyInfo = [.. SpkiPrefix, 0x04, .. x, .. y];
        DeviceId = Convert.ToHexStringLower(SHA256.HashData(SubjectPublicKeyInfo))[..32];
    }

    public byte[] X { get; }

    public byte[] Y { get; }

    /// <summary>Canonical DER SubjectPublicKeyInfo (named curve, uncompressed point).</summary>
    public byte[] SubjectPublicKeyInfo { get; }

    /// <summary>First 128 bits of SHA-256 over the canonical SubjectPublicKeyInfo, lowercase hex.</summary>
    public string DeviceId { get; }

    /// <summary>Parses a PEM public key; anything but P-256 is <c>invalid_public_key</c>.</summary>
    public static DevicePublicKey Parse(string pem)
    {
        var block = PemBlocks.First(pem, "PUBLIC KEY", "RSA PUBLIC KEY");
        return block is { Label: "PUBLIC KEY" } && FromSubjectPublicKeyInfo(block.Value.Der) is { } key
            ? key
            : throw new RejectedRequestException("invalid_public_key");
    }

    /// <summary>The key in a DER SubjectPublicKeyInfo, or null unless it is a valid P-256 point.</summary>
    public static DevicePublicKey? FromSubjectPublicKeyInfo(ReadOnlyMemory<byte> der)
    {
        try
        {
            var reader = new AsnReader(der, AsnEncodingRules.DER);
            var info = reader.ReadSequence();
            reader.ThrowIfNotEmpty();
            var algorithm = info.ReadSequence();
            var point = info.ReadBitString(out var unusedBits);
            info.ThrowIfNotEmpty();
            if (algorithm.ReadObjectIdentifier() != EcPublicKey || !algorithm.HasData
                || algorithm.PeekTag() != Asn1Tag.ObjectIdentifier || algorithm.ReadObjectIdentifier() != Prime256V1 || unusedBits != 0)
            {
                return null;
            }

            algorithm.ThrowIfNotEmpty();
            return FromPoint(point);
        }
        catch (AsnContentException)
        {
            return null;
        }
    }

    public bool Verify(ReadOnlySpan<byte> data, ReadOnlySpan<byte> derSignature, HashAlgorithmName hash)
    {
        using var key = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = X, Y = Y } });
        try
        {
            return key.VerifyData(data, derSignature, hash, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static DevicePublicKey? FromPoint(byte[] point)
    {
        BigInteger x, y;
        if (point.Length == 65 && point[0] is 0x04 or 0x06 or 0x07)
        {
            x = Unsigned(point.AsSpan(1, 32));
            y = Unsigned(point.AsSpan(33, 32));
            if (point[0] != 0x04 && (int)(y & 1) != (point[0] & 1))
            {
                return null;
            }
        }
        else if (point.Length == 33 && point[0] is 0x02 or 0x03)
        {
            x = Unsigned(point.AsSpan(1, 32));
            var root = BigInteger.ModPow(Curve(x), (P + 1) / 4, P);
            y = (int)(root & 1) == (point[0] & 1) ? root : (P - root) % P;
        }
        else
        {
            return null;
        }

        if (x >= P || y >= P || BigInteger.ModPow(y, 2, P) != Curve(x))
        {
            return null;
        }

        return new DevicePublicKey(Fixed(x), Fixed(y));
    }

    /// <summary>x³ − 3x + b mod p.</summary>
    private static BigInteger Curve(BigInteger x) => ((((BigInteger.ModPow(x, 3, P) - (3 * x) + B) % P) + P) % P);

    private static BigInteger Unsigned(ReadOnlySpan<byte> bytes) => new(bytes, isUnsigned: true, isBigEndian: true);

    private static byte[] Fixed(BigInteger value)
    {
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        return [.. new byte[32 - bytes.Length], .. bytes];
    }
}
