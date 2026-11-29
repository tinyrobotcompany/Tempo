using Tempo.Certificates.Domain.Json;

namespace Tempo.Certificates.Domain.Tests;

/// <summary>json.loads(bytes): detect_encoding, then decode with "surrogatepass".</summary>
public sealed class PythonTextDecoderTests
{
    [Theory]
    [InlineData(new byte[] { 0x41, 0xc3, 0xa9 }, "0041 00E9")]
    [InlineData(new byte[] { 0xe2, 0x82, 0xac }, "20AC")]
    [InlineData(new byte[] { 0xf0, 0x9d, 0x84, 0x9e }, "D834 DD1E")]
    [InlineData(new byte[] { 0xf4, 0x8f, 0xbf, 0xbf }, "DBFF DFFF")]
    [InlineData(new byte[] { 0xf1, 0x80, 0x80, 0x80 }, "D8C0 DC00")]
    [InlineData(new byte[] { 0xed, 0xa0, 0x80 }, "D800")]
    [InlineData(new byte[] { 0xed, 0xbf, 0xbf }, "DFFF")]
    [InlineData(new byte[] { 0xef, 0xbb, 0xbf, 0x41 }, "0041")]
    [InlineData(new byte[] { 0x00, 0x41 }, "0041")]
    [InlineData(new byte[] { 0x41, 0x00 }, "0041")]
    [InlineData(new byte[] { 0xff, 0xfe, 0x00, 0xd8 }, "D800")]
    [InlineData(new byte[] { 0xfe, 0xff, 0xd8, 0x3d, 0xde, 0x00 }, "D83D DE00")]
    [InlineData(new byte[] { 0x00, 0x00, 0xfe, 0xff, 0x00, 0x01, 0xf6, 0x00 }, "D83D DE00")]
    [InlineData(new byte[] { 0xff, 0xfe, 0x00, 0x00, 0x00, 0xd8, 0x00, 0x00 }, "D800")]
    [InlineData(new byte[] { 0x00, 0x00, 0x00, 0x41 }, "0041")]
    [InlineData(new byte[] { 0x41, 0x00, 0x00, 0x00 }, "0041")]
    [InlineData(new byte[] { 0x41, 0x00, 0x42, 0x00 }, "0041 0042")]
    [InlineData(new byte[] { 0x00, 0x41, 0x00, 0x42 }, "0041 0042")]
    [InlineData(new byte[] { 0x41 }, "0041")]
    public void Decodes_like_cpython(byte[] bytes, string expectedUnits) =>
        // Expected UTF-16 code units in hex: attribute strings cannot carry lone surrogates.
        Assert.Equal(expectedUnits, string.Join(' ', PythonTextDecoder.Decode(bytes).Select(unit => ((int)unit).ToString("X4", System.Globalization.CultureInfo.InvariantCulture))));

    [Theory]
    [InlineData(new byte[] { 0xff })]
    [InlineData(new byte[] { 0x80 })]
    [InlineData(new byte[] { 0xc0, 0x80 })]
    [InlineData(new byte[] { 0xc1, 0xbf })]
    [InlineData(new byte[] { 0xc2 })]
    [InlineData(new byte[] { 0xc2, 0x41 })]
    [InlineData(new byte[] { 0xe0, 0x80, 0x80 })]
    [InlineData(new byte[] { 0xe1, 0x80 })]
    [InlineData(new byte[] { 0xe1, 0x80, 0x41 })]
    [InlineData(new byte[] { 0xf0, 0x80, 0x80, 0x80 })]
    [InlineData(new byte[] { 0xf4, 0x90, 0x80, 0x80 })]
    [InlineData(new byte[] { 0xf5, 0x80, 0x80, 0x80 })]
    [InlineData(new byte[] { 0xf0, 0x90, 0x80 })]
    [InlineData(new byte[] { 0xff, 0xfe, 0x41 })]
    [InlineData(new byte[] { 0x00, 0x00, 0xfe, 0xff, 0x00, 0x11, 0x00, 0x00 })]
    [InlineData(new byte[] { 0x00, 0x00, 0x00, 0x41, 0x00 })]
    public void Rejects_what_cpython_cannot_decode(byte[] bytes) =>
        Assert.Throws<InvalidJsonException>(() => PythonTextDecoder.Decode(bytes));
}
