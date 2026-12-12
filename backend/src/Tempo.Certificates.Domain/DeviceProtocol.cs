namespace Tempo.Certificates.Domain;

/// <summary>Constants of device wire contract v1 (docs/DEVICE_CERTIFICATE_SERVICE.md).</summary>
public static class DeviceProtocol
{
    public const int MaxBodyBytes = 6144;

    public const int MaxClockSkewSeconds = 300;

    /// <summary>Signed prefix: the signature covers these bytes followed by the unmodified body.</summary>
    public static ReadOnlySpan<byte> SignatureContext => "TEMPO-DEVICE-V1\nPOST\n/v1/device\n"u8;
}
