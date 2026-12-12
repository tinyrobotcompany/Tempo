using Tempo.Certificates.Domain.Json;

namespace Tempo.Certificates.Domain;

/// <summary>
/// Port of protocol.decode: the same checks, in the same order, with the same
/// rejection codes. JSON acceptance follows CPython json.loads (see
/// <see cref="PythonJsonParser"/>), including duplicate-key rejection when each
/// object closes.
/// </summary>
public static class RequestDecoder
{
    private static readonly string[] Common = ["device_id", "action", "nonce", "issued_at"];

    public static DeviceRequest Decode(ReadOnlySpan<byte> body)
    {
        if (body.IsEmpty || body.Length > DeviceProtocol.MaxBodyBytes)
        {
            throw new RejectedRequestException("request_too_large", 413);
        }

        JsonValue root;
        try
        {
            root = PythonJsonParser.Parse(body, RejectDuplicates);
        }
        catch (InvalidJsonException)
        {
            throw new RejectedRequestException("invalid_json");
        }

        if (root is not JsonObject data)
        {
            throw new RejectedRequestException("invalid_request");
        }

        // Duplicates are already rejected by code point, so two equal .NET keys here are names
        // CPython sees as distinct (surrogates); neither is a protocol field, so it is an extra field.
        var fields = new Dictionary<string, JsonValue>(StringComparer.Ordinal);
        if (!data.Members.All(member => fields.TryAdd(member.Key, member.Value)))
        {
            throw new RejectedRequestException("invalid_fields");
        }

        if (!fields.TryGetValue("action", out var actionValue) || actionValue is not JsonString { Value: var action }
            || Extra(action) is not { } extra || !SameKeys(fields.Keys, extra))
        {
            throw new RejectedRequestException("invalid_fields");
        }

        var deviceId = fields["device_id"] is JsonString { Value: var id } && IsLowerHex(id, 32)
            ? id
            : throw new RejectedRequestException("invalid_device_id");
        var nonce = fields["nonce"] is JsonString { Value: var n } && IsLowerHex(n, 64)
            ? n
            : throw new RejectedRequestException("invalid_nonce");
        var issuedAt = fields["issued_at"] is JsonInteger { Value: var time }
            ? time
            : throw new RejectedRequestException("invalid_time");

        return new DeviceRequest(
            deviceId,
            action,
            nonce,
            issuedAt,
            fields.GetValueOrDefault("csr"),
            fields.GetValueOrDefault("address"));
    }

    private static void RejectDuplicates(IReadOnlyList<string> names)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (!seen.Add(name))
            {
                throw new RejectedRequestException("duplicate_field");
            }
        }
    }

    private static string[]? Extra(string action) => action switch
    {
        DeviceAction.Certificate => ["csr"],
        DeviceAction.Address => ["address"],
        DeviceAction.Status => [],
        _ => null,
    };

    private static bool SameKeys(IEnumerable<string> keys, string[] extra)
    {
        var expected = new HashSet<string>(Common.Concat(extra), StringComparer.Ordinal);
        return expected.SetEquals(keys);
    }

    private static bool IsLowerHex(string value, int length) =>
        value.Length == length && value.All(character => char.IsAsciiDigit(character) || character is >= 'a' and <= 'f');
}
