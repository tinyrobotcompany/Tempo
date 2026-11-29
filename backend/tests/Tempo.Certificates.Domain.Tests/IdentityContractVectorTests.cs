using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Tempo.Certificates.Domain.Json;

namespace Tempo.Certificates.Domain.Tests;

/// <summary>
/// Address, hostname, device id, signature and CSR rules must give the same
/// answer as protocol.py for every shared vector (the Python service tests run
/// the same file).
/// </summary>
public sealed class IdentityContractVectorTests
{
    private const string File = "identity-vectors.json";

    public static TheoryData<string> AddressCases => ContractVectors.Names(File, "address");

    public static TheoryData<string> HostnameCases => ContractVectors.Names(File, "hostname");

    public static TheoryData<string> DeviceIdCases => ContractVectors.Names(File, "device_id");

    public static TheoryData<string> SignatureCases => ContractVectors.Names(File, "signature");

    public static TheoryData<string> CsrCases => ContractVectors.Names(File, "csr");

    [Theory]
    [MemberData(nameof(AddressCases))]
    public void Lan_address_matches_the_python_service(string name)
    {
        var item = ContractVectors.Case(File, "address", name);
        Check(item, () => LanAddress.Validate(ToJsonValue(item.GetProperty("value"))));
    }

    [Theory]
    [MemberData(nameof(HostnameCases))]
    public void Hostname_matches_the_python_service(string name)
    {
        var item = ContractVectors.Case(File, "hostname", name);
        Check(item, () => DeviceHostname.For(item.GetProperty("id").GetString()!, item.GetProperty("suffix").GetString()!));
    }

    [Theory]
    [MemberData(nameof(DeviceIdCases))]
    public void Device_id_matches_the_python_service(string name)
    {
        var item = ContractVectors.Case(File, "device_id", name);
        var pem = Input(item, "keys", "key");
        Check(item, () => DevicePublicKey.Parse(Assert.IsType<JsonString>(pem).Value).DeviceId);
    }

    [Theory]
    [MemberData(nameof(SignatureCases))]
    public void Signature_check_matches_the_python_service(string name)
    {
        var item = ContractVectors.Case(File, "signature", name);
        var root = ContractVectors.Root(File);
        var pem = root.GetProperty("keys").GetProperty(item.GetProperty("key").GetString()!).GetString()!;
        var signature = item.TryGetProperty("signature_text", out var text)
            ? text.GetString()!
            : root.GetProperty("signatures").GetProperty(item.GetProperty("signature").GetString()!).GetString()!;
        var suffix = item.TryGetProperty("body_suffix", out var extra) ? extra.GetString() : string.Empty;
        var body = Encoding.UTF8.GetBytes(root.GetProperty("body").GetString() + suffix);
        var issuedAt = BigInteger.Parse(item.GetProperty("issued_at").GetString()!, CultureInfo.InvariantCulture);

        Check(item, () =>
        {
            RequestSignature.Authenticate(issuedAt, body, signature, pem, item.GetProperty("now").GetInt64());
            return null;
        });
    }

    [Theory]
    [MemberData(nameof(CsrCases))]
    public void Csr_policy_matches_the_python_service(string name)
    {
        var item = ContractVectors.Case(File, "csr", name);
        var value = Input(item, "csrs", "csr");
        Check(item, () =>
        {
            CsrPolicy.Validate(value, item.GetProperty("hostname").GetString()!);
            return null;
        });
    }

    private static JsonValue? Input(JsonElement item, string table, string field)
    {
        if (item.TryGetProperty("json", out var json))
        {
            return ToJsonValue(json);
        }

        var text = item.TryGetProperty("text", out var literal)
            ? literal.GetString()!
            : ContractVectors.Root(File).GetProperty(table).GetProperty(item.GetProperty(field).GetString()!).GetString()!;
        if (item.TryGetProperty("replace", out var replace))
        {
            text = text.Replace(replace[0].GetString()!, replace[1].GetString(), StringComparison.Ordinal);
        }

        if (item.TryGetProperty("crlf", out var crlf) && crlf.GetBoolean())
        {
            text = text.Replace("\n", "\r\n", StringComparison.Ordinal);
        }

        text = Optional(item, "prefix") + text + Optional(item, "suffix");
        if (item.TryGetProperty("pad_to", out var padTo))
        {
            text = text.PadRight(padTo.GetInt32(), '\n');
        }

        return new JsonString(text);
    }

    private static string Optional(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) ? value.GetString()! : string.Empty;

    private static JsonValue? ToJsonValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => new JsonString(value.GetString()!),
        JsonValueKind.Number when value.TryGetInt64(out var integer) => new JsonInteger(integer),
        JsonValueKind.Number => new JsonFloat(value.GetDouble()),
        JsonValueKind.True => new JsonBoolean(true),
        JsonValueKind.False => new JsonBoolean(false),
        JsonValueKind.Null => JsonNull.Instance,
        JsonValueKind.Array => new JsonArray(value.EnumerateArray().Select(element => ToJsonValue(element)!).ToList()),
        _ => new JsonObject(value.EnumerateObject().Select(member => new KeyValuePair<string, JsonValue>(member.Name, ToJsonValue(member.Value)!)).ToList()),
    };

    private static void Check(JsonElement item, Func<object?> call)
    {
        var expect = item.GetProperty("expect");
        try
        {
            var value = call();
            Assert.True(expect.TryGetProperty("value", out var expected), $"expected {expect}, got value {value}");
            Assert.Equal(expected.ValueKind == JsonValueKind.Null ? null : expected.GetString(), value as string);
        }
        catch (RejectedRequestException rejected)
        {
            Assert.True(expect.TryGetProperty("rejected", out var code), $"expected {expect}, got {rejected.Code}");
            Assert.Equal(code.GetString(), rejected.Code);
            Assert.Equal(expect.GetProperty("status").GetInt32(), rejected.Status);
        }
        catch (Exception error) when (error is not Xunit.Sdk.XunitException)
        {
            Assert.True(expect.TryGetProperty("exception", out _), $"expected {expect}, got {error.GetType().Name}");
        }
    }
}
