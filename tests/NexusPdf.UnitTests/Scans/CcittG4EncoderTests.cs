using System.Security.Cryptography;
using NexusPdf.Imaging.Scans;

namespace NexusPdf.UnitTests.Scans;

/// <summary>
/// CCITT G4 (ITU-T T.6). Эталон — libtiff: на тех же картинках поток обязан
/// совпасть байт в байт, тогда его прочитает любая программа. Эталоны сняты
/// с картинок, где чернила закодированы чёрными пробегами, как пишем мы.
/// </summary>
public sealed class CcittG4EncoderTests
{
    private static byte[] Ink(int w, int h, Func<int, int, bool> ink)
    {
        var data = new byte[w * h];
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
            data[y * w + x] = ink(x, y) ? (byte)1 : (byte)0;
        return data;
    }

    [Theory]
    [InlineData("white", 16, 4, "f0010010")]
    [InlineData("blocks", 40, 10,
        "26a670ce19c3ffce19c338670ffc9a99c338670fff38670ce19c3ff26a670ce19c3ffc004004")]
    [InlineData("long-run", 2700, 3, "901fd9309180080080")]
    public void Matches_Libtiff_Byte_For_Byte(string pattern, int w, int h, string expectedHex)
    {
        Func<int, int, bool> ink = pattern switch
        {
            "blocks" => (x, y) => (x / 5 + y / 2) % 2 == 0,
            // белый пробег длиннее 2560 — ветка «2560 и ещё makeup»
            "long-run" => (x, y) => y == 1 && x is >= 2650 and < 2660,
            _ => (_, _) => false,
        };
        Assert.Equal(expectedHex, Convert.ToHexStringLower(CcittG4Encoder.Encode(Ink(w, h, ink), w, h)));
    }

    [Fact]
    public void Matches_Libtiff_On_Mixed_Runs()
    {
        const int w = 300, h = 20;
        var data = CcittG4Encoder.Encode(Ink(w, h, (x, y) => x % 97 < y % 7 || (x * x + 3 * x * y) % 23 == 0), w, h);
        Assert.Equal(603, data.Length);
        Assert.Equal("865072b47915111b9fa2a295f826104e5b1e2266de0f99a27d085921813642b4",
            Convert.ToHexStringLower(SHA256.HashData(data)));
    }

    [Fact]
    public void Any_Non_Zero_Byte_Is_Ink()
    {
        var ones = Ink(40, 10, (x, y) => (x / 5 + y / 2) % 2 == 0);
        var full = ones.Select(v => v == 0 ? (byte)0 : (byte)255).ToArray();
        Assert.Equal(CcittG4Encoder.Encode(ones, 40, 10), CcittG4Encoder.Encode(full, 40, 10));
    }
}
