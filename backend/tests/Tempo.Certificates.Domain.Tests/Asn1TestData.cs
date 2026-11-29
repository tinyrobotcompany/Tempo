using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Text;

namespace Tempo.Certificates.Domain.Tests;

/// <summary>Builds DER structures that OpenSSL's CLI cannot produce, for edge-case tests.</summary>
internal static class Asn1TestData
{
    public const string Hostname = "d-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.tempo.tinyrobotcompany.io";

    public static string Pem(string label, byte[] der) => PemEncoding.WriteString(label, der) + "\n";

    public static byte[] Spki(ECDsa key, Action<AsnWriter>? parameters = null, byte[]? point = null, int unusedBits = 0, bool trailing = false)
    {
        var q = key.ExportParameters(false).Q;
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence())
            {
                writer.WriteObjectIdentifier("1.2.840.10045.2.1");
                if (parameters is null)
                {
                    writer.WriteObjectIdentifier("1.2.840.10045.3.1.7");
                }
                else
                {
                    parameters(writer);
                }
            }

            writer.WriteBitString(point ?? [0x04, .. q.X!, .. q.Y!], unusedBits);
        }

        return trailing ? [.. writer.Encode(), 0x00] : writer.Encode();
    }

    public sealed class Csr
    {
        public int Version { get; init; }

        public Action<AsnWriter>? Subject { get; init; }

        public bool Attributes { get; init; } = true;

        public bool ExtraAttributeFirst { get; init; }

        public List<(string Id, bool? Critical, byte[] Value)>? Extensions { get; init; }

        public string SignatureAlgorithm { get; init; } = "1.2.840.10045.4.3.2";

        public HashAlgorithmName Hash { get; init; } = HashAlgorithmName.SHA256;

        public int SignatureUnusedBits { get; init; }

        public ECDsa Key { get; init; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        public static byte[] San(Action<AsnWriter> names)
        {
            var writer = new AsnWriter(AsnEncodingRules.DER);
            using (writer.PushSequence())
            {
                names(writer);
            }

            return writer.Encode();
        }

        public static byte[] DnsSan(string name) =>
            San(writer => writer.WriteCharacterString(UniversalTagNumber.IA5String, name, new Asn1Tag(TagClass.ContextSpecific, 2)));

        public string ToPem()
        {
            var info = new AsnWriter(AsnEncodingRules.DER);
            using (info.PushSequence())
            {
                info.WriteInteger(Version);
                using (info.PushSequence())
                {
                    if (Subject is null)
                    {
                        using (info.PushSetOf())
                        using (info.PushSequence())
                        {
                            info.WriteObjectIdentifier("2.5.4.3");
                            info.WriteCharacterString(UniversalTagNumber.UTF8String, Hostname);
                        }
                    }
                    else
                    {
                        Subject(info);
                    }
                }

                info.WriteEncodedValue(Spki(Key));
                if (Attributes)
                {
                    using (info.PushSetOf(new Asn1Tag(TagClass.ContextSpecific, 0)))
                    {
                        if (ExtraAttributeFirst)
                        {
                            using (info.PushSequence())
                            {
                                info.WriteObjectIdentifier("1.2.840.113549.1.9.7");
                                using (info.PushSetOf())
                                {
                                    info.WriteCharacterString(UniversalTagNumber.UTF8String, "challenge");
                                }
                            }
                        }

                        using (info.PushSequence())
                        {
                            info.WriteObjectIdentifier("1.2.840.113549.1.9.14");
                            using (info.PushSetOf())
                            using (info.PushSequence())
                            {
                                foreach (var (id, critical, value) in Extensions ?? [("2.5.29.17", null, DnsSan(Hostname))])
                                {
                                    using (info.PushSequence())
                                    {
                                        info.WriteObjectIdentifier(id);
                                        if (critical is { } flag)
                                        {
                                            info.WriteBoolean(flag);
                                        }

                                        info.WriteOctetString(value);
                                    }
                                }
                            }
                        }
                    }
                }
            }

            var signedInfo = info.Encode();
            var request = new AsnWriter(AsnEncodingRules.DER);
            using (request.PushSequence())
            {
                request.WriteEncodedValue(signedInfo);
                using (request.PushSequence())
                {
                    request.WriteObjectIdentifier(SignatureAlgorithm);
                }

                var signature = Key.SignData(signedInfo, Hash, DSASignatureFormat.Rfc3279DerSequence);
                request.WriteBitString(SignatureUnusedBits == 0 ? signature : [.. signature, 0x80], SignatureUnusedBits);
            }

            return Pem("CERTIFICATE REQUEST", request.Encode());
        }
    }

    public static string Utf8(string text) => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));
}
