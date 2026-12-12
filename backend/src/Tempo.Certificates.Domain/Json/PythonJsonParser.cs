using System.Globalization;
using System.Numerics;
using System.Text;

namespace Tempo.Certificates.Domain.Json;

/// <summary>
/// CPython 3.14 <c>json.loads</c> acceptance, reproduced exactly where the wire
/// contract can observe it: JSON whitespace only; NaN, Infinity and -Infinity;
/// lone surrogate escapes; the 4,300-digit integer limit; no trailing commas or
/// data. <paramref name="objectClosed"/> runs when each object closes, like
/// <c>object_pairs_hook</c>, so a duplicate-key check fires in the same order. It receives
/// each member name as CPython compares it, code point by code point: a surrogate that is
/// a code point of its own never equals half of a pair.
/// The parser is iterative, so nesting depth is bounded only by the body size.
/// </summary>
public static class PythonJsonParser
{
    /// <summary>sys.int_info.default_max_str_digits.</summary>
    private const int MaxIntegerDigits = 4300;

    public static JsonValue Parse(
        ReadOnlySpan<byte> bytes,
        Action<IReadOnlyList<string>>? objectClosed = null) =>
        new Scanner(PythonTextDecoder.DecodeText(bytes), objectClosed).Document();

    private sealed class Frame
    {
        public List<JsonValue>? Items { get; init; }

        public List<KeyValuePair<string, JsonValue>>? Members { get; init; }

        public List<string> Names { get; } = [];

        public string Key { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;
    }

    private sealed class Scanner(DecodedText decoded, Action<IReadOnlyList<string>>? objectClosed)
    {
        private readonly string text = decoded.Text;
        private readonly Stack<Frame> frames = new();
        private int index;

        public JsonValue Document()
        {
            Skip();
            var value = Values();
            Skip();
            return index == text.Length ? value : throw new InvalidJsonException("extra data");
        }

        private JsonValue Values()
        {
            while (true)
            {
                var value = Value();
                while (value is not null)
                {
                    if (!frames.TryPeek(out var frame))
                    {
                        return value;
                    }

                    value = frame.Members is { } members ? Member(frame, members, value) : Item(frame.Items!, value);
                }
            }
        }

        /// <summary>A complete value, or null after opening a non-empty container.</summary>
        private JsonValue? Value()
        {
            if (index >= text.Length)
            {
                throw new InvalidJsonException("expecting value");
            }

            switch (text[index])
            {
                case '"':
                    return new JsonString(String(null));
                case '{':
                    index++;
                    Skip();
                    if (Peek('}'))
                    {
                        index++;
                        return Close([], []);
                    }

                    var frame = new Frame { Members = [] };
                    Key(frame);
                    frames.Push(frame);
                    return null;
                case '[':
                    index++;
                    Skip();
                    if (Peek(']'))
                    {
                        index++;
                        return new JsonArray([]);
                    }

                    frames.Push(new Frame { Items = [] });
                    return null;
                case 'n' when Literal("null"):
                    return JsonNull.Instance;
                case 't' when Literal("true"):
                    return new JsonBoolean(true);
                case 'f' when Literal("false"):
                    return new JsonBoolean(false);
                case 'N' when Literal("NaN"):
                    return new JsonFloat(double.NaN);
                case 'I' when Literal("Infinity"):
                    return new JsonFloat(double.PositiveInfinity);
                case '-' when Literal("-Infinity"):
                    return new JsonFloat(double.NegativeInfinity);
                default:
                    return Number();
            }
        }

        private JsonValue? Member(Frame frame, List<KeyValuePair<string, JsonValue>> members, JsonValue value)
        {
            members.Add(new(frame.Key, value));
            frame.Names.Add(frame.Name);
            Skip();
            if (Peek('}'))
            {
                index++;
                frames.Pop();
                return Close(members, frame.Names);
            }

            Expect(',');
            Skip();
            Key(frame);
            return null;
        }

        private JsonValue? Item(List<JsonValue> items, JsonValue value)
        {
            items.Add(value);
            Skip();
            if (Peek(']'))
            {
                index++;
                frames.Pop();
                return new JsonArray(items);
            }

            Expect(',');
            Skip();
            return null;
        }

        private JsonObject Close(List<KeyValuePair<string, JsonValue>> members, List<string> names)
        {
            objectClosed?.Invoke(names);
            return new JsonObject(members);
        }

        /// <summary>A member name, then the colon; leaves the scanner at the value.</summary>
        private void Key(Frame frame)
        {
            if (!Peek('"'))
            {
                throw new InvalidJsonException("expecting property name enclosed in double quotes");
            }

            var name = new StringBuilder();
            frame.Key = String(name);
            frame.Name = name.ToString();
            Skip();
            Expect(':');
            Skip();
        }

        /// <summary>
        /// A string. When <paramref name="name"/> is given, it receives the string as CPython
        /// compares it: U+FFFF and every surrogate that is a code point of its own are prefixed
        /// with U+FFFF, so only code-point-equal strings give equal names.
        /// </summary>
        private string String(StringBuilder? name)
        {
            index++;
            var value = new StringBuilder();
            while (true)
            {
                if (index >= text.Length)
                {
                    throw new InvalidJsonException("unterminated string");
                }

                var character = text[index++];
                if (character == '"')
                {
                    return value.ToString();
                }

                if (character < 0x20)
                {
                    throw new InvalidJsonException("invalid control character");
                }

                var position = index - 1;
                var part = character == '\\' ? Escape() : character.ToString();
                value.Append(part);
                if (name is not null)
                {
                    var alone = part.Length == 1 && char.IsSurrogate(part[0]) && (character == '\\' || decoded.Alone.Contains(position));
                    name.Append(alone || part == "\uffff" ? "\uffff" + part : part);
                }
            }
        }

        private string Escape()
        {
            if (index >= text.Length)
            {
                throw new InvalidJsonException("unterminated string");
            }

            var escape = text[index++];
            switch (escape)
            {
                case '"' or '\\' or '/':
                    return escape.ToString();
                case 'b':
                    return "\b";
                case 'f':
                    return "\f";
                case 'n':
                    return "\n";
                case 'r':
                    return "\r";
                case 't':
                    return "\t";
                case 'u':
                    var unit = Hex();
                    // CPython joins a high surrogate with an immediately following low-surrogate escape.
                    if (char.IsHighSurrogate(unit) && index + 5 < text.Length && text[index] == '\\' && text[index + 1] == 'u')
                    {
                        var start = index;
                        index += 2;
                        var low = Hex();
                        if (char.IsLowSurrogate(low))
                        {
                            return new string([unit, low]);
                        }

                        index = start;
                    }

                    return unit.ToString();
                default:
                    throw new InvalidJsonException("invalid escape");
            }
        }

        private char Hex()
        {
            if (index + 4 > text.Length
                || !ushort.TryParse(text.AsSpan(index, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var unit))
            {
                throw new InvalidJsonException("invalid \\uXXXX escape");
            }

            index += 4;
            return (char)unit;
        }

        private JsonValue Number()
        {
            var start = index;
            if (Peek('-'))
            {
                index++;
            }

            var digitsStart = index;
            if (index < text.Length && text[index] is >= '1' and <= '9')
            {
                while (index < text.Length && char.IsAsciiDigit(text[index]))
                {
                    index++;
                }
            }
            else if (Peek('0'))
            {
                index++;
            }
            else
            {
                throw new InvalidJsonException("expecting value");
            }

            var integerDigits = index - digitsStart;
            var isFloat = false;
            if (index + 1 < text.Length && text[index] == '.' && char.IsAsciiDigit(text[index + 1]))
            {
                index += 2;
                Digits();
                isFloat = true;
            }

            if (index + 1 < text.Length && text[index] is 'e' or 'E')
            {
                var exponent = index++;
                if (index + 1 < text.Length && text[index] is '-' or '+')
                {
                    index++;
                }

                if (Digits())
                {
                    isFloat = true;
                }
                else
                {
                    index = exponent;
                }
            }

            var number = text.AsSpan(start, index - start);
            if (isFloat)
            {
                return new JsonFloat(double.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture));
            }

            return integerDigits > MaxIntegerDigits
                ? throw new InvalidJsonException("exceeds the limit (4300 digits) for integer string conversion")
                : new JsonInteger(BigInteger.Parse(number, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture));
        }

        private bool Digits()
        {
            var start = index;
            while (index < text.Length && char.IsAsciiDigit(text[index]))
            {
                index++;
            }

            return index > start;
        }

        private bool Literal(string literal)
        {
            if (index + literal.Length > text.Length || string.CompareOrdinal(text, index, literal, 0, literal.Length) != 0)
            {
                return false;
            }

            index += literal.Length;
            return true;
        }

        private bool Peek(char expected) => index < text.Length && text[index] == expected;

        private void Expect(char expected)
        {
            if (!Peek(expected))
            {
                throw new InvalidJsonException($"expecting '{expected}'");
            }

            index++;
        }

        private void Skip()
        {
            while (index < text.Length && text[index] is ' ' or '\t' or '\n' or '\r')
            {
                index++;
            }
        }
    }
}
