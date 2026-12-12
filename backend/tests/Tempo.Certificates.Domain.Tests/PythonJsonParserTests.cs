using System.Numerics;
using System.Text;
using Tempo.Certificates.Domain.Json;

namespace Tempo.Certificates.Domain.Tests;

public sealed class PythonJsonParserTests
{
    private static JsonValue Parse(string text) => PythonJsonParser.Parse(Encoding.UTF8.GetBytes(text));

    [Fact]
    public void Object_members_keep_their_order_and_values()
    {
        var value = Assert.IsType<JsonObject>(Parse("""{"b":1,"a":"x","c":[true,false,null],"d":{}}"""));

        Assert.Equal(["b", "a", "c", "d"], value.Members.Select(member => member.Key));
        Assert.Equal(new BigInteger(1), Assert.IsType<JsonInteger>(value.Members[0].Value).Value);
        Assert.Equal("x", Assert.IsType<JsonString>(value.Members[1].Value).Value);
        var list = Assert.IsType<JsonArray>(value.Members[2].Value);
        Assert.Equal([true, false], list.Items.Take(2).Select(item => Assert.IsType<JsonBoolean>(item).Value));
        Assert.Same(JsonNull.Instance, list.Items[2]);
        Assert.Empty(Assert.IsType<JsonObject>(value.Members[3].Value).Members);
    }

    [Theory]
    [InlineData("1.5", 1.5)]
    [InlineData("-2e3", -2000)]
    [InlineData("0.25E-1", 0.025)]
    [InlineData("1e999", double.PositiveInfinity)]
    [InlineData("-Infinity", double.NegativeInfinity)]
    [InlineData("Infinity", double.PositiveInfinity)]
    public void Floats_and_named_constants_become_python_floats(string text, double expected) =>
        Assert.Equal(expected, Assert.IsType<JsonFloat>(Parse(text)).Value);

    [Fact]
    public void NaN_is_a_float() => Assert.True(double.IsNaN(Assert.IsType<JsonFloat>(Parse("NaN")).Value));

    [Theory]
    [InlineData("-0", "0")]
    [InlineData("-12", "-12")]
    [InlineData("98765432109876543210", "98765432109876543210")]
    public void Integers_are_exact(string text, string expected) =>
        Assert.Equal(BigInteger.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), Assert.IsType<JsonInteger>(Parse(text)).Value);

    [Fact]
    public void Escapes_decode_like_cpython()
    {
        Assert.Equal("\b\f\n\r\t\"\\/", Assert.IsType<JsonString>(Parse("\"\\b\\f\\n\\r\\t\\\"\\\\\\/\"")).Value);
        Assert.Equal("\U0001F600", Assert.IsType<JsonString>(Parse("\"\\ud83d\\ude00\"")).Value);
        Assert.Equal([0xd800, 'A'], Units(Parse("\"\\ud800\\u0041\"")));
        Assert.Equal([0xd800, 0xd800, 0xdc00], Units(Parse("\"\\ud800\\ud800\\udc00\"")));
        Assert.Equal([0xdc00], Units(Parse("\"\\uDC00\"")));
        Assert.Equal([0xd800], Units(Parse("\"\\ud800\"")));
    }

    private static int[] Units(JsonValue value) => Assert.IsType<JsonString>(value).Value.Select(unit => (int)unit).ToArray();

    [Theory]
    [InlineData("")]
    [InlineData("tru")]
    [InlineData("fals")]
    [InlineData("Na")]
    [InlineData("Infinit")]
    [InlineData("-Infinit")]
    [InlineData("[1 2]")]
    [InlineData("[")]
    [InlineData("{")]
    [InlineData("{\"a\"")]
    [InlineData("{\"a\":")]
    [InlineData("{\"a\":1")]
    [InlineData("{\"a\":1,")]
    [InlineData("{\"a\":1 \"b\":2}")]
    [InlineData("\"\\")]
    [InlineData("\"\\u12\"")]
    [InlineData("\"\\ud800\\u12\"")]
    [InlineData("-a")]
    [InlineData("]")]
    public void Malformed_text_is_invalid_json(string text) =>
        Assert.Throws<InvalidJsonException>(() => Parse(text));

    [Fact]
    public void Object_hook_sees_every_object_when_it_closes()
    {
        var closed = new List<int>();
        PythonJsonParser.Parse(Encoding.UTF8.GetBytes("""{"a":{"b":{}},"c":[{"d":1}]}"""), members => closed.Add(members.Count));

        Assert.Equal([0, 1, 1, 2], closed);
    }
    // Names are compared as CPython compares str: code point by code point. The first name is
    // the raw characters, the second the same text as JSON escapes. (Attribute strings are
    // stored as UTF-8, which cannot hold a lone surrogate, so the cases pass escapes.)
    [Theory]
    [InlineData("utf-32", @"\ud83d\ude00", false)] // two UTF-32 surrogate values: two code points
    [InlineData("utf-16", @"\ud83d\ude00", true)] // a valid UTF-16 pair: one code point
    [InlineData("utf-16", @"\ud83d", true)] // a lone surrogate, raw or escaped: one code point
    [InlineData("utf-16", @"\ud83dx", true)]
    [InlineData("utf-8", @"\uffff", true)] // U+FFFF itself, raw and escaped
    public void Member_names_compare_by_code_point(string encoding, string escaped, bool same)
    {
        var names = new List<string>();
        var text = "{\"" + System.Text.RegularExpressions.Regex.Unescape(escaped) + "\":1,\"" + escaped + "\":2}";
        var bytes = encoding switch
        {
            "utf-32" => [0xff, 0xfe, 0, 0, .. Units(text, 4)],
            "utf-16" => [0xff, 0xfe, .. Units(text, 2)],
            _ => Encoding.UTF8.GetBytes(text),
        };

        PythonJsonParser.Parse(bytes, names.AddRange);

        Assert.Equal(same, names[0] == names[1]);
    }

    // Each UTF-16 unit written as is, little-endian (Encoding.Unicode would replace a lone
    // surrogate); with 4 bytes a pair stays two UTF-32 surrogate values.
    private static byte[] Units(string text, int width) =>
        [.. text.SelectMany(unit => new byte[] { (byte)unit, (byte)(unit >> 8), 0, 0 }.Take(width))];
}
