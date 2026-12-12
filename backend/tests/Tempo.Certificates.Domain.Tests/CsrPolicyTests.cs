using System.Formats.Asn1;
using System.Security.Cryptography;
using Tempo.Certificates.Domain.Json;
using static Tempo.Certificates.Domain.Tests.Asn1TestData;

namespace Tempo.Certificates.Domain.Tests;

/// <summary>CSR edge cases beyond the shared vectors (structures OpenSSL's CLI cannot emit).</summary>
public sealed class CsrPolicyTests
{
    private static void Invalid(string pem) =>
        Assert.Equal("invalid_csr", Assert.Throws<RejectedRequestException>(() => CsrPolicy.Validate(pem, Hostname)).Code);

    [Fact]
    public void A_well_formed_request_is_accepted_and_exposes_its_key()
    {
        var csr = new Csr();

        var result = CsrPolicy.Validate(new JsonString(csr.ToPem()), Hostname);

        Assert.Equal(csr.Key.ExportParameters(false).Q.X, result.Key.X);
    }

    [Theory]
    [InlineData("1.2.840.10045.4.1", "SHA1")]
    [InlineData("1.2.840.10045.4.3.4", "SHA512")]
    public void Other_ecdsa_hashes_python_accepts_are_accepted(string algorithm, string hash) =>
        CsrPolicy.Validate(new Csr { SignatureAlgorithm = algorithm, Hash = new HashAlgorithmName(hash) }.ToPem(), Hostname);

    [Fact]
    public void Unsupported_signature_algorithm_is_invalid() =>
        Invalid(new Csr { SignatureAlgorithm = "1.2.840.113549.1.1.11" }.ToPem());

    [Fact]
    public void Signature_bit_string_with_unused_bits_is_invalid() =>
        Invalid(new Csr { SignatureUnusedBits = 7 }.ToPem());

    [Fact]
    public void Unrelated_attributes_are_ignored_like_python() =>
        CsrPolicy.Validate(new Csr { ExtraAttributeFirst = true }.ToPem(), Hostname);

    [Fact]
    public void Printable_string_common_name_matches_by_value() =>
        CsrPolicy.Validate(new Csr { Subject = Name(writer => writer.WriteCharacterString(UniversalTagNumber.PrintableString, Hostname)) }.ToPem(), Hostname);

    [Fact]
    public void Non_string_common_name_is_invalid() =>
        Invalid(new Csr { Subject = Name(writer => writer.WriteOctetString([1, 2])) }.ToPem());

    [Fact]
    public void Empty_subject_is_invalid() =>
        Invalid(new Csr { Subject = _ => { } }.ToPem());

    [Fact]
    public void Missing_attributes_are_invalid() =>
        Invalid(new Csr { Attributes = false }.ToPem());

    [Fact]
    public void Empty_extension_list_is_invalid() =>
        Invalid(new Csr { Extensions = [] }.ToPem());

    [Fact]
    public void Explicit_default_false_critical_flag_is_a_der_error() =>
        Invalid(new Csr { Extensions = [("2.5.29.17", false, Csr.DnsSan(Hostname))] }.ToPem());

    [Fact]
    public void Explicit_true_critical_flag_is_accepted() =>
        CsrPolicy.Validate(new Csr { Extensions = [("2.5.29.17", true, Csr.DnsSan(Hostname))] }.ToPem(), Hostname);

    [Fact]
    public void San_with_a_second_name_after_the_dns_name_is_invalid() =>
        Invalid(new Csr
        {
            Extensions = [("2.5.29.17", null, Csr.San(writer =>
            {
                writer.WriteCharacterString(UniversalTagNumber.IA5String, Hostname, new Asn1Tag(TagClass.ContextSpecific, 2));
                writer.WriteCharacterString(UniversalTagNumber.IA5String, Hostname, new Asn1Tag(TagClass.ContextSpecific, 2));
            }))],
        }.ToPem());

    [Fact]
    public void Malformed_san_value_is_invalid() =>
        Invalid(new Csr { Extensions = [("2.5.29.17", null, [0x04, 0x00])] }.ToPem());

    [Fact]
    public void Duplicate_extension_is_a_service_error_as_in_python()
    {
        // cryptography raises DuplicateExtension, which is not a ValueError.
        var pem = new Csr { Extensions = [("2.5.29.17", null, Csr.DnsSan(Hostname)), ("2.5.29.17", null, Csr.DnsSan(Hostname))] }.ToPem();

        Assert.Throws<NotSupportedException>(() => CsrPolicy.Validate(pem, Hostname));
    }

    [Fact]
    public void Unsupported_version_is_a_service_error_as_in_python() =>
        // cryptography raises InvalidVersion, which is not a ValueError.
        Assert.Throws<NotSupportedException>(() => CsrPolicy.Validate(new Csr { Version = 1 }.ToPem(), Hostname));

    [Fact]
    public void Truncated_or_padded_der_is_invalid()
    {
        var der = Convert.FromBase64String(string.Concat(new Csr().ToPem().Split('\n').Where(line => !line.StartsWith('-'))));

        Invalid(Pem("CERTIFICATE REQUEST", der[..^5]));
        Invalid(Pem("CERTIFICATE REQUEST", [.. der, 0x00]));
    }

    [Fact]
    public void Null_and_lone_surrogates_are_invalid()
    {
        Assert.Throws<RejectedRequestException>(() => CsrPolicy.Validate((string?)null, Hostname));
        Assert.Throws<RejectedRequestException>(() => CsrPolicy.Validate((JsonValue?)null, Hostname));
        Invalid("\ud800" + new Csr().ToPem());
        Invalid(new Csr().ToPem() + "\udc00");
    }

    [Fact]
    public void Length_counts_code_points_like_python()
    {
        // One astral character is a single Python code point but two UTF-16 units.
        var pem = "\U0001F600\n" + new Csr().ToPem();
        var padded = pem + new string('\n', 4096 - (pem.Length - 1));

        CsrPolicy.Validate(padded, Hostname);
        Invalid(padded + "\n");
    }

    private static Action<AsnWriter> Name(Action<AsnWriter> value) => writer =>
    {
        using (writer.PushSetOf())
        using (writer.PushSequence())
        {
            writer.WriteObjectIdentifier("2.5.4.3");
            value(writer);
        }
    };
}
