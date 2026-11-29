using System.Text.Json;
using Tempo.Certificates.Domain.Json;

namespace Tempo.Certificates.Domain.Tests;

/// <summary>
/// Request decoding must give the same answer as protocol.decode in the Python
/// service for every shared vector (services/certificates/tests/test_service.py
/// runs the same file).
/// </summary>
public sealed class DecodeContractVectorTests
{
    private const string File = "decode-vectors.json";

    public static TheoryData<string> Cases => ContractVectors.Names(File, "decode");

    [Theory]
    [MemberData(nameof(Cases))]
    public void Decoding_matches_the_python_service(string name)
    {
        var item = ContractVectors.Case(File, "decode", name);
        var expect = item.GetProperty("expect");

        var outcome = Outcome(ContractVectors.Body(item));

        if (expect.TryGetProperty("accepted", out var accepted))
        {
            var request = Assert.IsType<DeviceRequest>(outcome);
            Assert.Equal(accepted.GetProperty("action").GetString(), request.Action);
            Assert.Equal(ContractVectors.Text(accepted.GetProperty("issued_at")), request.IssuedAt.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var extra = accepted.GetProperty("extra_type");
            Assert.Equal(extra.ValueKind == JsonValueKind.Null ? null : extra.GetString(), PythonTypeName(request.Csr ?? request.Address));
        }
        else
        {
            var rejected = Assert.IsType<RejectedRequestException>(outcome);
            Assert.Equal(expect.GetProperty("rejected").GetString(), rejected.Code);
            Assert.Equal(expect.GetProperty("status").GetInt32(), rejected.Status);
        }
    }

    private static object Outcome(byte[] body)
    {
        try
        {
            return RequestDecoder.Decode(body);
        }
        catch (RejectedRequestException rejected)
        {
            return rejected;
        }
    }

    private static string? PythonTypeName(JsonValue? value) => value switch
    {
        null => null,
        JsonString => "str",
        JsonInteger => "int",
        JsonFloat => "float",
        JsonBoolean => "bool",
        JsonNull => "NoneType",
        JsonArray => "list",
        JsonObject => "dict",
        _ => throw new InvalidOperationException(value.GetType().Name),
    };
}
