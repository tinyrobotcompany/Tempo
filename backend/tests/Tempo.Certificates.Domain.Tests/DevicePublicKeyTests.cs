using System.Formats.Asn1;
using System.Numerics;
using System.Security.Cryptography;
using static Tempo.Certificates.Domain.Tests.Asn1TestData;

namespace Tempo.Certificates.Domain.Tests;

/// <summary>SubjectPublicKeyInfo edge cases beyond the shared vectors.</summary>
public sealed class DevicePublicKeyTests
{
    private static readonly ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    private static readonly ECPoint Q = Key.ExportParameters(false).Q;

    private static readonly string Expected = DevicePublicKey.Parse(Pem("PUBLIC KEY", Spki(Key))).DeviceId;

    private static bool OddY => (Q.Y![^1] & 1) == 1;

    [Fact]
    public void Device_id_is_the_first_128_bits_of_the_canonical_spki_hash()
    {
        var key = DevicePublicKey.Parse(Pem("PUBLIC KEY", Spki(Key)));

        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Key.ExportSubjectPublicKeyInfo()))[..32], key.DeviceId);
        Assert.Equal(Key.ExportSubjectPublicKeyInfo(), key.SubjectPublicKeyInfo);
    }

    [Fact]
    public void Both_compressed_parities_decode_to_the_right_point()
    {
        byte[] right = [(byte)(OddY ? 0x03 : 0x02), .. Q.X!];
        byte[] wrong = [(byte)(OddY ? 0x02 : 0x03), .. Q.X!];

        Assert.Equal(Expected, DevicePublicKey.FromSubjectPublicKeyInfo(Spki(Key, point: right))!.DeviceId);
        Assert.NotEqual(Expected, DevicePublicKey.FromSubjectPublicKeyInfo(Spki(Key, point: wrong))!.DeviceId);
    }

    [Fact]
    public void Hybrid_points_need_the_matching_parity()
    {
        byte[] right = [(byte)(OddY ? 0x07 : 0x06), .. Q.X!, .. Q.Y!];
        byte[] wrong = [(byte)(OddY ? 0x06 : 0x07), .. Q.X!, .. Q.Y!];

        Assert.Equal(Expected, DevicePublicKey.FromSubjectPublicKeyInfo(Spki(Key, point: right))!.DeviceId);
        Assert.Null(DevicePublicKey.FromSubjectPublicKeyInfo(Spki(Key, point: wrong)));
    }

    public static TheoryData<string> Malformed => ["off-curve", "x-too-large", "infinity", "short", "no-parameters", "explicit-parameters", "other-curve", "unused-bits", "trailing", "truncated", "rsa-algorithm"];

    [Theory]
    [MemberData(nameof(Malformed))]
    public void Malformed_keys_are_rejected(string kind)
    {
        byte[] y = [.. Q.Y!];
        y[^1] ^= 1;
        var p = BigInteger.Parse("0ffffffff00000001000000000000000000000000ffffffffffffffffffffffff", System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
        byte[] large = [.. (p + 1).ToByteArray(isUnsigned: true, isBigEndian: true)];
        byte[] der = kind switch
        {
            "off-curve" => Spki(Key, point: [0x04, .. Q.X!, .. y]),
            "x-too-large" => Spki(Key, point: [0x02, .. large]),
            "infinity" => Spki(Key, point: [0x00]),
            "short" => Spki(Key, point: [0x04, .. Q.X!]),
            "no-parameters" => Spki(Key, parameters: _ => { }),
            "explicit-parameters" => Spki(Key, parameters: writer => { using (writer.PushSequence()) { writer.WriteInteger(1); } }),
            "other-curve" => Spki(Key, parameters: writer => writer.WriteObjectIdentifier("1.3.132.0.34")),
            "unused-bits" => Spki(Key, point: [0x04, .. Q.X!, .. Q.Y!, 0x00], unusedBits: 1),
            "trailing" => Spki(Key, trailing: true),
            "truncated" => Spki(Key)[..^3],
            _ => RsaSpki(),
        };

        Assert.Null(DevicePublicKey.FromSubjectPublicKeyInfo(der));
        Assert.Equal("invalid_public_key", Assert.Throws<RejectedRequestException>(() => DevicePublicKey.Parse(Pem("PUBLIC KEY", der))).Code);
    }

    [Fact]
    public void Rsa_public_key_label_is_rejected() =>
        Assert.Throws<RejectedRequestException>(() => DevicePublicKey.Parse(Pem("RSA PUBLIC KEY", Spki(Key))));

    [Fact]
    public void Verification_rejects_a_signature_that_is_not_der()
    {
        var key = DevicePublicKey.Parse(Pem("PUBLIC KEY", Spki(Key)));

        Assert.False(key.Verify("data"u8, [0x30, 0x02, 0x02, 0x00], HashAlgorithmName.SHA256));
        Assert.True(key.Verify("data"u8, Key.SignData("data"u8, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence), HashAlgorithmName.SHA256));
    }

    private static byte[] RsaSpki()
    {
        using var rsa = RSA.Create(1024);
        return rsa.ExportSubjectPublicKeyInfo();
    }
}
