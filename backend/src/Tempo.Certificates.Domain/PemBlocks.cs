using System.Text.RegularExpressions;

namespace Tempo.Certificates.Domain;

/// <summary>
/// Finds PEM blocks the way the PEM parser behind Python <c>cryptography</c> does:
/// text outside blocks is ignored, CRLF or LF line endings, and the first block
/// with an accepted label wins. Returns null when there is none or its base64
/// payload is invalid.
/// </summary>
public static partial class PemBlocks
{
    public static (string Label, byte[] Der)? First(string text, params string[] labels)
    {
        foreach (Match block in Block().Matches(text))
        {
            var label = block.Groups["label"].Value;
            if (!labels.Contains(label, StringComparer.Ordinal))
            {
                continue;
            }

            var payload = block.Groups["body"].Value.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal);
            return StrictBase64.TryDecode(payload, out var der) ? (label, der) : null;
        }

        return null;
    }

    [GeneratedRegex(@"-----BEGIN (?<label>[A-Z0-9 ]+)-----\r?\n(?<body>(?:[^-\r\n]*\r?\n)*?)-----END \k<label>-----", RegexOptions.CultureInvariant)]
    private static partial Regex Block();
}
