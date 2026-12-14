using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Application;

/// <summary>A device registration: <c>DeviceRegistry</c> row <c>(id, "identity")</c>.</summary>
public sealed record RegistryEntry(string Id, string PublicKey, string Hostname, string Serial, long RegisteredAt);

/// <summary>
/// Port of manufacturing.py: the factory registers a device by its P-256
/// PUBLIC key only (never a private key) and a serial of at most 64
/// characters; the id and hostname derive from the key.
/// </summary>
public static class FactoryAdmission
{
    private const int MaxSerialLength = 64;

    public static RegistryEntry Admit(string? publicKeyPem, string? serial, string suffix, long now)
    {
        var key = DevicePublicKey.Parse(publicKeyPem ?? throw new RejectedRequestException("invalid_public_key"));
        if (string.IsNullOrEmpty(serial) || serial.Length > MaxSerialLength)
        {
            throw new RejectedRequestException("invalid_serial");
        }

        return new RegistryEntry(key.DeviceId, publicKeyPem, DeviceHostname.For(key.DeviceId, suffix), serial, now);
    }
}

/// <summary><c>DeviceRegistry</c> as the factory step reaches it, with the caller's own token.</summary>
public interface IOperatorRegistry
{
    /// <summary>One read that only succeeds if Azure accepts the caller's token and role.</summary>
    Task CheckAccessAsync(CancellationToken cancellationToken);

    /// <summary>Adds the device; an existing one is <c>device_already_registered</c> (409), never overwritten.</summary>
    Task RegisterAsync(RegistryEntry entry, CancellationToken cancellationToken);
}
