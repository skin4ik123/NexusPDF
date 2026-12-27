using NexusPdf.Application;
using NexusPdf.Printing;

namespace NexusPdf.UnitTests;

public sealed class OptimizedRasterAndDiffTests
{
    [Fact]
    public void WordDiffMatchesMatrixIncludingTiesAndWordBoundaries()
    {
        var random = new Random(1399);
        int[] sizes = [0, 1, 2, 8, 9, 31, 63, 64, 65, 127, 128, 129, 257];
        foreach (var n in sizes)
        foreach (var m in sizes)
        foreach (var alphabet in new[] { 1, 3, 33 })
        {
            string[] Words(int count) => Enumerable.Range(0, count)
                .Select(_ => "слово" + random.Next(alphabet)).ToArray();
            var a = Words(n);
            var b = Words(m);
            Assert.Equal(ReferenceDiff(a, b), CompareSession.Diff(a, b));
        }
    }

    [Fact]
    public void DiffAtLimitAndCancellation()
    {
        var words = Enumerable.Range(0, 4000).Select(i => i.ToString()).ToArray();
        var changed = (string[])words.Clone();
        changed[2000] = "замена";
        var actual = CompareSession.Diff(words, changed);
        Assert.Equal(4, actual.Count);
        Assert.Equal(new TextDiffFragment("2000", TextDiffKind.Removed), actual[1]);
        Assert.Equal(new TextDiffFragment("замена", TextDiffKind.Added), actual[2]);
        Assert.Throws<OperationCanceledException>(() =>
            CompareSession.Diff(words, changed, new CancellationToken(true)));
    }

    private static List<TextDiffFragment> ReferenceDiff(string[] a, string[] b)
    {
        var lengths = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
        for (var j = b.Length - 1; j >= 0; j--)
            lengths[i, j] = a[i] == b[j] ? lengths[i + 1, j + 1] + 1 :
                Math.Max(lengths[i + 1, j], lengths[i, j + 1]);

        var parts = new List<TextDiffFragment>();
        var words = new List<string>();
        var kind = TextDiffKind.Same;
        void Flush()
        {
            if (words.Count == 0) return;
            var value = kind == TextDiffKind.Same && words.Count > 8
                ? string.Join(' ', words.Take(3)) + " … " + string.Join(' ', words.TakeLast(3))
                : string.Join(' ', words);
            parts.Add(new TextDiffFragment(value, kind));
            words.Clear();
        }

        int x = 0, y = 0;
        while (x < a.Length || y < b.Length)
        {
            var next = x < a.Length && y < b.Length && a[x] == b[y] ? TextDiffKind.Same :
                y == b.Length || (x < a.Length && lengths[x + 1, y] >= lengths[x, y + 1])
                    ? TextDiffKind.Removed : TextDiffKind.Added;
            if (kind != next) Flush();
            kind = next;
            words.Add(kind == TextDiffKind.Added ? b[y++] : a[x++]);
            if (kind == TextDiffKind.Same) y++;
        }
        Flush();
        return parts;
    }

    [Fact]
    public void GrayscaleMatchesIntegerWeightsForAllRgbAndPreservesAlphaAndTail()
    {
        var buffer = new byte[256 * 256 * 4 + 7];
        var expected = new byte[buffer.Length];
        for (var r = 0; r <= 255; r++)
        {
            for (var j = 0; j < 65536; j++)
            {
                var b = j & 255;
                var g = j >> 8;
                var o = 4 * j;
                buffer[o] = (byte)b;
                buffer[o + 1] = (byte)g;
                buffer[o + 2] = (byte)r;
                expected[o + 3] = buffer[o + 3] = (byte)(b ^ r);
                expected[o] = expected[o + 1] = expected[o + 2] = (byte)((299 * r + 587 * g + 114 * b) / 1000);
            }
            buffer[^7] = 255;
            expected[^7] = expected[^6] = expected[^5] = 29;
            buffer[^6] = buffer[^5] = 0;
            buffer[^1] = expected[^1] = 77;
            ColorConversion.ToGrayscale(buffer);
            Assert.True(expected.AsSpan().SequenceEqual(buffer), $"Red = {r}");
        }
    }

    [Theory]
    [InlineData(1, 123)]
    [InlineData(2, 251)]
    [InlineData(29, 7)]
    [InlineData(817, 1111)]
    public void MonochromeMatchesTwoRowsIncludingAlphaAndPartialRow(int width, int height)
    {
        var pixels = new byte[width * height * 4 + 3];
        new Random(width).NextBytes(pixels);
        var expected = (byte[])pixels.Clone();
        var current = new double[width + 2];
        var next = new double[width + 2];
        for (var y = 0; y < height; y++)
        {
            Array.Clear(next);
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                var value = (pixels[i + 2] * 299 + pixels[i + 1] * 587 + pixels[i] * 114) / 1000.0 + current[x + 1];
                var output = value < 186 ? 0 : 255;
                var error = value - output;
                expected[i] = expected[i + 1] = expected[i + 2] = (byte)output;
                current[x + 2] += error * 7 / 16;
                next[x] += error * 3 / 16;
                next[x + 1] += error * 5 / 16;
                next[x + 2] += error / 16;
            }
            (current, next) = (next, current);
        }
        ColorConversion.ToMonochrome(pixels, width);
        Assert.True(expected.AsSpan().SequenceEqual(pixels));
    }
}
