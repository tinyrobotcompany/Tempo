namespace Tempo.Certificates.Domain;

/// <summary>
/// <c>base64.b64decode(s, validate=True)</c> in CPython 3.14: ASCII only, standard
/// alphabet, no whitespace, no leading, excess or discontinuous padding, and
/// complete quads. Unused low bits of the final character are ignored.
/// </summary>
public static class StrictBase64
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

    public static bool TryDecode(string text, out byte[] bytes)
    {
        bytes = [];
        var output = new List<byte>(text.Length * 3 / 4);
        int quad = 0, pads = 0, accumulator = 0;
        var padding = false;
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (character == '=')
            {
                padding = true;
                if (quad == 0)
                {
                    return false;
                }

                if (quad >= 2 && quad + ++pads >= 4)
                {
                    if (index + 1 < text.Length)
                    {
                        return false;
                    }

                    quad = 0;
                    break;
                }

                continue;
            }

            var value = Alphabet.IndexOf(character, StringComparison.Ordinal);
            if (value < 0 || padding)
            {
                return false;
            }

            accumulator = (accumulator << 6) | value;
            if (quad > 0)
            {
                output.Add((byte)(accumulator >> (6 - (2 * quad))));
                accumulator &= (1 << (6 - (2 * quad))) - 1;
            }

            quad = (quad + 1) % 4;
        }

        if (quad != 0)
        {
            return false;
        }

        bytes = [.. output];
        return true;
    }
}
