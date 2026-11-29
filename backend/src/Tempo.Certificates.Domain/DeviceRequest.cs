using System.Numerics;
using Tempo.Certificates.Domain.Json;

namespace Tempo.Certificates.Domain;

/// <summary>
/// A structurally valid, not yet authenticated device request. <see cref="IssuedAt"/>
/// is exact (a JSON integer of any size); <see cref="Csr"/> and <see cref="Address"/>
/// keep the raw JSON value because their type is checked later, as in protocol.py.
/// </summary>
public sealed record DeviceRequest(
    string DeviceId,
    string Action,
    string Nonce,
    BigInteger IssuedAt,
    JsonValue? Csr,
    JsonValue? Address);
