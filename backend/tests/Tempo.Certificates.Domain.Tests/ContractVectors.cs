using System.Text;
using System.Text.Json;
using Tempo.Certificates.Architecture;

namespace Tempo.Certificates.Domain.Tests;

/// <summary>Loads the wire-contract vectors derived from the Python service (protocol.py and its tests).</summary>
internal static class ContractVectors
{
    public static JsonElement Load(string file, string section) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(ArchitectureRules.BackendRoot(), "tests", "contract", "v1", file)))
            .RootElement.GetProperty(section);

    public static JsonElement Root(string file) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(ArchitectureRules.BackendRoot(), "tests", "contract", "v1", file))).RootElement;

    public static TheoryData<string> Names(string file, string section)
    {
        var names = new TheoryData<string>();
        foreach (var item in Load(file, section).EnumerateArray())
        {
            names.Add(item.GetProperty("name").GetString()!);
        }

        return names;
    }

    public static JsonElement Case(string file, string section, string name) =>
        Load(file, section).EnumerateArray().Single(item => item.GetProperty("name").GetString() == name);

    /// <summary>Expands "body" (+ "pad"), "body_b64" or "body_parts" into the exact request bytes.</summary>
    public static byte[] Body(JsonElement item)
    {
        if (item.TryGetProperty("body_b64", out var raw))
        {
            return Convert.FromBase64String(raw.GetString()!);
        }

        if (item.TryGetProperty("body_parts", out var parts))
        {
            return Encoding.UTF8.GetBytes(Text(parts));
        }

        var body = item.GetProperty("body").GetString()!;
        var pad = item.TryGetProperty("pad", out var count) ? count.GetInt32() : 0;
        return Encoding.UTF8.GetBytes(body + new string(' ', pad));
    }

    /// <summary>A string, or an array of strings and [text, count] repeats.</summary>
    public static string Text(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            return value.GetString()!;
        }

        var text = new StringBuilder();
        foreach (var part in value.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.String)
            {
                text.Append(part.GetString());
            }
            else
            {
                text.Insert(text.Length, part[0].GetString(), part[1].GetInt32());
            }
        }

        return text.ToString();
    }
}
