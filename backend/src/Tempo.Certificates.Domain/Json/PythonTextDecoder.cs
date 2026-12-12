using System.Text;

namespace Tempo.Certificates.Domain.Json;

/// <summary>
/// The bytes-to-text step of CPython <c>json.loads(bytes)</c>: <c>json.detect_encoding</c>
/// picks UTF-8, UTF-8 with BOM, UTF-16 or UTF-32, then the text is decoded with the
/// <c>surrogatepass</c> error handler, so encoded lone surrogates are kept.
/// </summary>
public static class PythonTextDecoder
{
    public static string Decode(ReadOnlySpan<byte> bytes) => DecodeText(bytes).Text;

    /// <summary>
    /// The text, plus the positions of surrogate chars that are code points of their own in
    /// CPython (passed through by <c>surrogatepass</c>), as opposed to halves of one pair.
    /// </summary>
    internal static DecodedText DecodeText(ReadOnlySpan<byte> bytes)
    {
        if (Starts(bytes, 0x00, 0x00, 0xfe, 0xff))
        {
            return Utf32(bytes[4..], bigEndian: true);
        }

        if (Starts(bytes, 0xff, 0xfe, 0x00, 0x00))
        {
            return Utf32(bytes[4..], bigEndian: false);
        }

        if (Starts(bytes, 0xfe, 0xff))
        {
            return Utf16(bytes[2..], bigEndian: true);
        }

        if (Starts(bytes, 0xff, 0xfe))
        {
            return Utf16(bytes[2..], bigEndian: false);
        }

        if (Starts(bytes, 0xef, 0xbb, 0xbf))
        {
            return Utf8(bytes[3..]);
        }

        if (bytes.Length >= 4)
        {
            if (bytes[0] == 0)
            {
                return bytes[1] != 0 ? Utf16(bytes, bigEndian: true) : Utf32(bytes, bigEndian: true);
            }

            if (bytes[1] == 0)
            {
                return bytes[2] != 0 || bytes[3] != 0 ? Utf16(bytes, bigEndian: false) : Utf32(bytes, bigEndian: false);
            }
        }
        else if (bytes.Length == 2 && (bytes[0] == 0 || bytes[1] == 0))
        {
            return Utf16(bytes, bigEndian: bytes[0] == 0);
        }

        return Utf8(bytes);
    }

    private static bool Starts(ReadOnlySpan<byte> bytes, params ReadOnlySpan<byte> prefix) => bytes.StartsWith(prefix);

    private static DecodedText Utf16(ReadOnlySpan<byte> bytes, bool bigEndian)
    {
        if (bytes.Length % 2 != 0)
        {
            throw new InvalidJsonException("truncated UTF-16 data");
        }

        // surrogatepass: every 16-bit unit becomes one char; a valid pair is one code point,
        // any other surrogate is a code point of its own.
        var text = new char[bytes.Length / 2];
        for (var index = 0; index < text.Length; index++)
        {
            int first = bytes[2 * index], second = bytes[(2 * index) + 1];
            text[index] = (char)(bigEndian ? (first << 8) | second : (second << 8) | first);
        }

        var alone = new HashSet<int>();
        for (var index = 0; index < text.Length; index++)
        {
            if (char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
            {
                index++;
            }
            else if (char.IsSurrogate(text[index]))
            {
                alone.Add(index);
            }
        }

        return new DecodedText(new string(text), alone);
    }

    private static DecodedText Utf32(ReadOnlySpan<byte> bytes, bool bigEndian)
    {
        if (bytes.Length % 4 != 0)
        {
            throw new InvalidJsonException("truncated UTF-32 data");
        }

        var text = new StringBuilder(bytes.Length / 4);
        var alone = new HashSet<int>();
        for (var index = 0; index < bytes.Length; index += 4)
        {
            var unit = bytes.Slice(index, 4);
            var value = bigEndian
                ? (uint)((unit[0] << 24) | (unit[1] << 16) | (unit[2] << 8) | unit[3])
                : (uint)((unit[3] << 24) | (unit[2] << 16) | (unit[1] << 8) | unit[0]);
            Append(text, alone, value);
        }

        return new DecodedText(text.ToString(), alone);
    }

    private static DecodedText Utf8(ReadOnlySpan<byte> bytes)
    {
        var text = new StringBuilder(bytes.Length);
        var alone = new HashSet<int>();
        var index = 0;
        while (index < bytes.Length)
        {
            var lead = bytes[index];
            if (lead < 0x80)
            {
                text.Append((char)lead);
                index++;
                continue;
            }

            var (length, low, high) = lead switch
            {
                >= 0xc2 and <= 0xdf => (2, 0x80, 0xbf),
                0xe0 => (3, 0xa0, 0xbf),
                // 0xED A0..BF encodes a surrogate; surrogatepass accepts it.
                >= 0xe1 and <= 0xef => (3, 0x80, 0xbf),
                0xf0 => (4, 0x90, 0xbf),
                >= 0xf1 and <= 0xf3 => (4, 0x80, 0xbf),
                0xf4 => (4, 0x80, 0x8f),
                _ => throw new InvalidJsonException("invalid UTF-8 start byte"),
            };
            if (index + length > bytes.Length || bytes[index + 1] < low || bytes[index + 1] > high)
            {
                throw new InvalidJsonException("invalid UTF-8 continuation");
            }

            var value = (uint)(lead & (0xff >> (length + 1)));
            for (var offset = 1; offset < length; offset++)
            {
                var next = bytes[index + offset];
                if (offset > 1 && (next & 0xc0) != 0x80)
                {
                    throw new InvalidJsonException("invalid UTF-8 continuation");
                }

                value = (value << 6) | (uint)(next & 0x3f);
            }

            Append(text, alone, value);
            index += length;
        }

        return new DecodedText(text.ToString(), alone);
    }

    private static void Append(StringBuilder text, HashSet<int> alone, uint value)
    {
        if (value > 0x10ffff)
        {
            throw new InvalidJsonException("code point out of range");
        }

        if (value is >= 0xd800 and <= 0xdfff)
        {
            alone.Add(text.Length);
        }

        if (value >= 0x10000)
        {
            value -= 0x10000;
            text.Append((char)(0xd800 + (value >> 10))).Append((char)(0xdc00 + (value & 0x3ff)));
        }
        else
        {
            text.Append((char)value);
        }
    }
}

/// <summary>Decoded text and the positions of surrogate chars that are code points of their own.</summary>
internal sealed record DecodedText(string Text, IReadOnlySet<int> Alone);
