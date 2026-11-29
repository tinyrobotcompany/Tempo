using System.Formats.Asn1;
using System.Security.Cryptography;
using Tempo.Certificates.Domain.Json;

namespace Tempo.Certificates.Domain;

/// <summary>The device TLS key from a CSR that passed <see cref="CsrPolicy"/>.</summary>
public sealed record ValidatedCsr(DevicePublicKey Key);

/// <summary>
/// Port of protocol.validate_csr: a PEM PKCS#10 request (at most 4,096
/// characters) with a valid signature, a P-256 key, a subject of exactly
/// CN=&lt;hostname&gt;, and exactly one requested extension: a SAN holding exactly
/// that DNS name. Every failure is <c>invalid_csr</c>, except the two cases where
/// Python <c>cryptography</c> raises a non-ValueError (an unsupported CSR version
/// or a duplicated extension), which surface as service errors there too.
/// </summary>
public static class CsrPolicy
{
    private const string ExtensionRequest = "1.2.840.113549.1.9.14";
    private const string SubjectAlternativeName = "2.5.29.17";
    private const string CommonName = "2.5.4.3";

    private static readonly Dictionary<string, HashAlgorithmName> EcdsaSignatures = new(StringComparer.Ordinal)
    {
        ["1.2.840.10045.4.1"] = HashAlgorithmName.SHA1,
        ["1.2.840.10045.4.3.2"] = HashAlgorithmName.SHA256,
        ["1.2.840.10045.4.3.3"] = HashAlgorithmName.SHA384,
        ["1.2.840.10045.4.3.4"] = HashAlgorithmName.SHA512,
    };

    public static ValidatedCsr Validate(JsonValue? value, string expectedHostname) =>
        value is JsonString text ? Validate(text.Value, expectedHostname) : throw Invalid();

    public static ValidatedCsr Validate(string? pem, string expectedHostname)
    {
        // Python measures code points, and str.encode() fails on a lone surrogate.
        if (pem is null || pem.Length == 0 || CodePoints(pem) is not { } length || length > 4096
            || PemBlocks.First(pem, "CERTIFICATE REQUEST", "NEW CERTIFICATE REQUEST") is not { } block)
        {
            throw Invalid();
        }

        try
        {
            return Check(block.Der, expectedHostname);
        }
        catch (AsnContentException)
        {
            throw Invalid();
        }
    }

    private static ValidatedCsr Check(byte[] der, string expectedHostname)
    {
        var reader = new AsnReader(der, AsnEncodingRules.DER);
        var request = reader.ReadSequence();
        reader.ThrowIfNotEmpty();
        var signedInfo = request.ReadEncodedValue();
        var algorithm = request.ReadSequence();
        var signature = request.ReadBitString(out var unusedBits);
        request.ThrowIfNotEmpty();

        var info = new AsnReader(signedInfo, AsnEncodingRules.DER).ReadSequence();
        if (!info.TryReadInt32(out var version) || version != 0)
        {
            throw new NotSupportedException("Unsupported CSR version");
        }

        var subject = info.ReadEncodedValue();
        var key = DevicePublicKey.FromSubjectPublicKeyInfo(info.ReadEncodedValue());
        var attributes = info.ReadSetOf(new Asn1Tag(TagClass.ContextSpecific, 0));
        info.ThrowIfNotEmpty();

        if (key is null || unusedBits != 0 || !EcdsaSignatures.TryGetValue(algorithm.ReadObjectIdentifier(), out var hash)
            || !key.Verify(signedInfo.Span, signature, hash) || !SubjectIs(subject, expectedHostname)
            || Extensions(attributes) is not [{ Id: SubjectAlternativeName, Value: var san }] || !SanIs(san, expectedHostname))
        {
            throw Invalid();
        }

        return new ValidatedCsr(key);
    }

    private static bool SubjectIs(ReadOnlyMemory<byte> name, string expected)
    {
        var rdns = new AsnReader(name, AsnEncodingRules.DER).ReadSequence();
        var rdn = rdns.ReadSetOf();
        var attribute = rdn.ReadSequence();
        var matches = !rdns.HasData && !rdn.HasData && attribute.ReadObjectIdentifier() == CommonName
            && DirectoryString(attribute) == expected;
        attribute.ThrowIfNotEmpty();
        return matches;
    }

    private static string? DirectoryString(AsnReader reader)
    {
        var tag = reader.PeekTag();
        return tag.TagClass == TagClass.Universal && (UniversalTagNumber)tag.TagValue is UniversalTagNumber.UTF8String
            or UniversalTagNumber.PrintableString or UniversalTagNumber.IA5String or UniversalTagNumber.T61String
            or UniversalTagNumber.BMPString or UniversalTagNumber.UniversalString or UniversalTagNumber.VisibleString
            ? reader.ReadCharacterString((UniversalTagNumber)tag.TagValue)
            : null;
    }

    private static List<(string Id, byte[] Value)> Extensions(AsnReader attributes)
    {
        var extensions = new List<(string Id, byte[] Value)>();
        while (attributes.HasData)
        {
            var attribute = attributes.ReadSequence();
            if (attribute.ReadObjectIdentifier() != ExtensionRequest)
            {
                continue;
            }

            var values = attribute.ReadSetOf();
            var list = values.ReadSequence();
            while (list.HasData)
            {
                var extension = list.ReadSequence();
                var id = extension.ReadObjectIdentifier();
                // DER omits a DEFAULT FALSE; an explicit FALSE is a decoding error.
                if (extension.PeekTag() == Asn1Tag.Boolean && !extension.ReadBoolean())
                {
                    throw new AsnContentException("explicit DEFAULT value");
                }

                extensions.Add((id, extension.ReadOctetString()));
                extension.ThrowIfNotEmpty();
            }

            values.ThrowIfNotEmpty();
        }

        if (extensions.Select(extension => extension.Id).Distinct(StringComparer.Ordinal).Count() != extensions.Count)
        {
            throw new NotSupportedException("Duplicate extension");
        }

        return extensions;
    }

    private static bool SanIs(byte[] value, string expected)
    {
        var names = new AsnReader(value, AsnEncodingRules.DER).ReadSequence();
        var dnsName = new Asn1Tag(TagClass.ContextSpecific, 2);
        if (names.PeekTag() != dnsName)
        {
            return false;
        }

        var name = names.ReadCharacterString(UniversalTagNumber.IA5String, dnsName);
        return !names.HasData && name == expected;
    }

    private static int? CodePoints(string text)
    {
        var count = 0;
        for (var index = 0; index < text.Length; index++, count++)
        {
            if (char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
            {
                index++;
            }
            else if (char.IsSurrogate(text[index]))
            {
                return null;
            }
        }

        return count;
    }

    private static RejectedRequestException Invalid() => new("invalid_csr");
}
