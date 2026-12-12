using System.Numerics;

namespace Tempo.Certificates.Domain.Json;

/// <summary>A JSON value as CPython json.loads produces it (int, float, str, bool, None, list, dict).</summary>
public abstract record JsonValue;

public sealed record JsonString(string Value) : JsonValue;

/// <summary>Python <c>int</c>: exact, of any size.</summary>
public sealed record JsonInteger(BigInteger Value) : JsonValue;

/// <summary>Python <c>float</c>, including NaN and the infinities json.loads accepts.</summary>
public sealed record JsonFloat(double Value) : JsonValue;

public sealed record JsonBoolean(bool Value) : JsonValue;

public sealed record JsonNull : JsonValue
{
    public static readonly JsonNull Instance = new();

    private JsonNull()
    {
    }
}

public sealed record JsonArray(IReadOnlyList<JsonValue> Items) : JsonValue;

/// <summary>Members in document order, duplicates included (the caller decides).</summary>
public sealed record JsonObject(IReadOnlyList<KeyValuePair<string, JsonValue>> Members) : JsonValue;
