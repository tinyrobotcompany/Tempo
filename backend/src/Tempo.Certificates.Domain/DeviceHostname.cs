using System.Text.RegularExpressions;

namespace Tempo.Certificates.Domain;

/// <summary>Port of protocol.hostname: <c>d-&lt;device id&gt;.&lt;suffix&gt;</c>.</summary>
public static partial class DeviceHostname
{
    public static string For(string identifier, string suffix)
    {
        if (!IsDeviceId(identifier))
        {
            throw new RejectedRequestException("invalid_device_id");
        }

        // A misconfigured suffix is a service fault, not a device error (ValueError in Python).
        if (!Suffix().IsMatch(suffix) || suffix.Length > 60)
        {
            throw new ArgumentException("Invalid configured DNS suffix", nameof(suffix));
        }

        return "d-" + identifier + "." + suffix;
    }

    public static bool IsDeviceId(string identifier) =>
        identifier.Length == 32 && identifier.All(character => char.IsAsciiDigit(character) || character is >= 'a' and <= 'f');

    [GeneratedRegex(@"\A[a-z0-9-]+(?:\.[a-z0-9-]+)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Suffix();
}
