using Tempo.Certificates.Domain.Json;

namespace Tempo.Certificates.Domain;

/// <summary>
/// Port of protocol.validate_address: a strict dotted-quad IPv4 address
/// (CPython <c>ipaddress</c> rules: four ASCII-decimal octets, no leading zeros)
/// inside 10/8, 172.16/12 or 192.168/16. Returns the canonical text.
/// </summary>
public static class LanAddress
{
    public static string Validate(JsonValue? value) =>
        value is JsonString text ? Validate(text.Value) : throw Invalid();

    public static string Validate(string? value)
    {
        var octets = value?.Split('.');
        if (octets is not { Length: 4 } || !octets.All(IsOctet))
        {
            throw Invalid();
        }

        var bytes = octets.Select(octet => int.Parse(octet, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var isPrivate = bytes[0] == 10
            || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            || (bytes[0] == 192 && bytes[1] == 168);
        return isPrivate ? string.Join('.', bytes) : throw Invalid();
    }

    private static bool IsOctet(string octet) =>
        octet.Length is >= 1 and <= 3
        && octet.All(char.IsAsciiDigit)
        && (octet == "0" || octet[0] != '0')
        && int.Parse(octet, System.Globalization.CultureInfo.InvariantCulture) <= 255;

    private static RejectedRequestException Invalid() => new("invalid_lan_address");
}
