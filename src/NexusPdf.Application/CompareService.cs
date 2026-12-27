using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Application;

/// <summary>Итог сравнения одной пары страниц (без растров).</summary>
public sealed record PageCompareInfo(
    int PageIndex,
    bool OnlyInFirst,
    bool OnlyInSecond,
    bool SizeMismatch,
    double DiffPercent,
    long DiffPixels)
{
    // Порог АБСОЛЮТНЫЙ (не процент площади!): замена одной цифры в дате —
    // это ~20-60 пикселей, а 0.01% страницы Letter — уже 86. Инструмент
    // сравнения не имеет права называть такое «идентичными».
    public const long DiffPixelThreshold = 4;

    public int FirstIndex { get; init; } = OnlyInSecond ? -1 : PageIndex;
    public int SecondIndex { get; init; } = OnlyInFirst ? -1 : PageIndex;
    public bool Moved { get; init; }
    public PageValueChanges? Values { get; init; }
    public string PairLabel => $"{Number(FirstIndex)} → {Number(SecondIndex)}";
    private static string Number(int index) => index < 0 ? "—" : (index + 1).ToString();

    public bool IsDifferent => Moved ||
        OnlyInFirst || OnlyInSecond || SizeMismatch || DiffPixels > DiffPixelThreshold;
}

/// <summary>Пара растров страницы на общем канвасе + маска отличий (byte на пиксель, 1 — отличие).</summary>
public sealed record PageCompareImages(
    RenderedPageImage? First,
    RenderedPageImage? Second,
    byte[]? DiffMask,
    int Width,
    int Height);

public sealed record CompareSummary(
    IReadOnlyList<PageCompareInfo> Pages,
    int DifferentPages,
    string FirstPath,
    string SecondPath);

public enum TextDiffKind
{
    Same = 0,
    Added = 1,
    Removed = 2,
    /// <summary>Страницы слишком длинные для пословного сравнения.</summary>
    TooLong = 3,
}

/// <summary>Фраза пословного diff: общая (сокращённая), добавленная или удалённая.</summary>
public sealed record TextDiffFragment(string Text, TextDiffKind Kind);

/// <summary>
/// Визуальное сравнение двух PDF: страницы попарно рендерятся при одном DPI
/// на общий белый канвас и сравниваются попиксельно с допуском на сглаживание.
/// Это сравнение ИЗОБРАЖЕНИЯ страниц, а не структуры: перестановка невидимых
/// объектов не считается отличием, любое видимое изменение — считается.
/// Сессия держит оба файла открытыми: сводка считается сразу, растры пары
/// отдаются по требованию (иначе стостраничные документы съели бы гигабайты).
/// </summary>
public sealed class CompareSession : IAsyncDisposable
{
    private const double RenderDpi = 96.0;
    private const int MaxCompareSide = 2200;

    // Сумма |ΔR|+|ΔG|+|ΔB| выше порога — отличие; ниже — шум сглаживания.
    private const int ChannelTolerance = 40;

    private readonly IPdfDocumentHandle _first;
    private readonly IPdfDocumentHandle _second;

    private CompareSession(IPdfDocumentHandle first, IPdfDocumentHandle second, string firstPath, string secondPath)
    {
        _first = first;
        _second = second;
        FirstPath = firstPath;
        SecondPath = secondPath;
    }

    public string FirstPath { get; }
    public string SecondPath { get; }

    public static async Task<CompareSession> OpenAsync(
        IPdfRenderEngine engine,
        string firstPath, string? firstPassword,
        string secondPath, string? secondPassword,
        CancellationToken ct)
    {
        var first = await engine.OpenAsync(firstPath, firstPassword, ct).ConfigureAwait(false);
        try
        {
            var second = await engine.OpenAsync(secondPath, secondPassword, ct).ConfigureAwait(false);
            return new CompareSession(first, second, firstPath, secondPath);
        }
        catch
        {
            await first.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Полный проход по парам страниц: только статистика отличий.</summary>
    private PagePair[]? _alignment;
    private PagePair Pair(int row) => _alignment is { } pairs ? pairs[row] :
        new(row < _first.Info.PageCount ? row : -1, row < _second.Info.PageCount ? row : -1);

    public async Task<CompareSummary> AnalyzeAsync(IProgress<(int Done, int Total)>? progress,
        CancellationToken ct, bool align = false, bool compareValues = false)
    {
        _alignment = align ? PageAlignment.Align(
            await PageAlignment.FingerprintAsync(_first, ct).ConfigureAwait(false),
            await PageAlignment.FingerprintAsync(_second, ct).ConfigureAwait(false)) : null;
        var total = _alignment?.Length ?? Math.Max(_first.Info.PageCount, _second.Info.PageCount);
        var pages = new List<PageCompareInfo>(total);
        var different = 0;
        var remaining = 20_000;
        for (var i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (info, _) = await ComparePageAsync(i, keepImages: false, ct).ConfigureAwait(false);
            if (compareValues)
            {
                var changes = await ReadValuesAsync(info, remaining, ct).ConfigureAwait(false);
                info = info with { Values = changes };
                remaining -= changes.Changes.Count;
            }
            if (info.IsDifferent)
                different++;
            pages.Add(info);
            progress?.Report((i + 1, total));
        }
        return new CompareSummary(pages, different, FirstPath, SecondPath);
    }

    private async Task<PageValueChanges> ReadValuesAsync(PageCompareInfo page, int remaining, CancellationToken ct)
    {
        if (remaining <= 0) return PageValueChanges.Skipped(ValueScanStatus.LimitExceeded);
        try
        {
            var before = page.FirstIndex >= 0
                ? await _first.GetPageTextAsync(page.FirstIndex, ct).ConfigureAwait(false) : null;
            var after = page.SecondIndex >= 0
                ? await _second.GetPageTextAsync(page.SecondIndex, ct).ConfigureAwait(false) : null;
            return ValueComparison.Compare(before, after, remaining, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Повреждённый текстовый слой не отменяет визуальную сверку.
            return PageValueChanges.Skipped(ValueScanStatus.ReadFailed);
        }
    }

    /// <summary>Растры и маска отличий одной пары страниц (для просмотра).</summary>
    public async Task<PageCompareImages> GetPageImagesAsync(int pageIndex, CancellationToken ct)
    {
        var (_, images) = await ComparePageAsync(pageIndex, keepImages: true, ct).ConfigureAwait(false);
        return images!;
    }

    // Пословный diff перестаёт быть полезным на слишком длинных страницах —
    // и защищает O(n·m)-LCS от квадратичного взрыва.
    private const int MaxDiffWords = 4000;

    /// <summary>
    /// Пословные отличия текстовых слоёв пары страниц (LCS): фразы
    /// «удалено из первого» / «добавлено во втором» и сокращённые общие.
    /// Пустой список — текстовых отличий нет (или текста нет вовсе).
    /// </summary>
    public async Task<IReadOnlyList<TextDiffFragment>> GetPageTextDiffAsync(int pageIndex, CancellationToken ct)
    {
        var pair = Pair(pageIndex);
        var textA = pair.Left >= 0
            ? await _first.GetPageTextAsync(pair.Left, ct).ConfigureAwait(false) : "";
        var textB = pair.Right >= 0
            ? await _second.GetPageTextAsync(pair.Right, ct).ConfigureAwait(false) : "";

        var wordsA = Tokenize(textA);
        var wordsB = Tokenize(textB);
        if (wordsA.Length == 0 && wordsB.Length == 0)
            return Array.Empty<TextDiffFragment>();
        if (wordsA.Length > MaxDiffWords || wordsB.Length > MaxDiffWords)
            return new[] { new TextDiffFragment("", TextDiffKind.TooLong) };
        if (wordsA.SequenceEqual(wordsB, StringComparer.Ordinal))
            return Array.Empty<TextDiffFragment>();

        return await Task.Run(() => Diff(wordsA, wordsB, ct), ct).ConfigureAwait(false);
    }

    private static string[] Tokenize(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    // Битовый LCS. Слова первой страницы обходятся с конца. Бит n-1-x
    // столбца y равен LCS(x,y) - LCS(x+1,y). Если он нулевой, удаление
    // не укорачивает решение. Сюда же попадают ничьи, как в старом diff.
    // Храним по биту на ячейку, одновременно считаем 64 позиции.
    private static ulong[] LcsChanges(string[] a, string[] b, int stride, CancellationToken ct)
    {
        var matches = new Dictionary<string, ulong[]>(StringComparer.Ordinal);
        for (var i = 0; i < a.Length; i++)
        {
            var word = a[a.Length - 1 - i];
            if (!matches.TryGetValue(word, out var mask))
                matches.Add(word, mask = new ulong[stride]);
            mask[i >> 6] |= 1UL << (i & 63);
        }

        var changes = new ulong[(b.Length + 1) * stride];
        for (var y = b.Length - 1; y >= 0; y--)
        {
            ct.ThrowIfCancellationRequested();
            var row = changes.AsSpan(y * stride, stride);
            var prev = changes.AsSpan((y + 1) * stride, stride);
            if (!matches.TryGetValue(b[y], out var mask))
            {
                prev.CopyTo(row);
                continue;
            }

            // S' = X & ~(X - ((S << 1) | 1)), X = S | mask.
            // Сдвиг и вычитание идут через границы 64-битных блоков.
            ulong carry = 1, borrow = 0;
            for (var k = 0; k < stride; k++)
            {
                var old = prev[k];
                var union = old | mask[k];
                var shifted = (old << 1) | carry;
                var diff = unchecked(union - shifted - borrow);
                borrow = union < shifted || (union == shifted && borrow != 0) ? 1UL : 0;
                carry = old >> 63;
                row[k] = union & ~diff;
            }
        }
        return changes;
    }

    internal static IReadOnlyList<TextDiffFragment> Diff(string[] a, string[] b, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var n = a.Length;
        var m = b.Length;
        var stride = (n + 63) >> 6;
        var changes = LcsChanges(a, b, stride, ct);

        var fragments = new List<TextDiffFragment>();
        var kind = TextDiffKind.Same;
        var words = new List<string>();

        void Flush()
        {
            if (words.Count == 0) return;
            var text = kind == TextDiffKind.Same && words.Count > 8
                ? string.Join(' ', words.Take(3)) + " … " + string.Join(' ', words.TakeLast(3))
                : string.Join(' ', words);
            fragments.Add(new TextDiffFragment(text, kind));
            words.Clear();
        }

        void Append(TextDiffKind next, string word)
        {
            if (next != kind)
            {
                Flush();
                kind = next;
            }
            words.Add(word);
        }

        var x = 0;
        var y = 0;
        while (x < n && y < m)
        {
            if (a[x] == b[y])
            {
                Append(TextDiffKind.Same, a[x]);
                x++;
                y++;
            }
            else if ((changes[y * stride + ((n - 1 - x) >> 6)] & (1UL << ((n - 1 - x) & 63))) == 0)
            {
                Append(TextDiffKind.Removed, a[x]);
                x++;
            }
            else
            {
                Append(TextDiffKind.Added, b[y]);
                y++;
            }
        }
        while (x < n) Append(TextDiffKind.Removed, a[x++]);
        while (y < m) Append(TextDiffKind.Added, b[y++]);
        Flush();
        return fragments;
    }

    private async Task<(PageCompareInfo Info, PageCompareImages? Images)> ComparePageAsync(
        int pageIndex, bool keepImages, CancellationToken ct)
    {
        var pair = Pair(pageIndex);
        var inFirst = pair.Left >= 0;
        var inSecond = pair.Right >= 0;
        if (!inFirst || !inSecond)
        {
            var only = inFirst ? _first : _second;
            var index = inFirst ? pair.Left : pair.Right;
            var size = only.Info.Pages[index];
            var scaleOnly = ScaleFor(Math.Max(size.WidthPoints, size.HeightPoints));
            var (w, h) = PixelSize(size, scaleOnly);
            var info = new PageCompareInfo(pageIndex, inFirst, inSecond, false, 100, w * (long)h) { FirstIndex = pair.Left, SecondIndex = pair.Right };
            if (!keepImages)
                return (info, null);
            var image = await only.RenderPageAsync(index, w, h, 0, ct).ConfigureAwait(false);
            return (info, new PageCompareImages(
                inFirst ? image : null, inSecond ? image : null, null, w, h));
        }

        var sizeA = _first.Info.Pages[pair.Left];
        var sizeB = _second.Info.Pages[pair.Right];
        var sizeMismatch =
            Math.Abs(sizeA.WidthPoints - sizeB.WidthPoints) > 1 ||
            Math.Abs(sizeA.HeightPoints - sizeB.HeightPoints) > 1;

        // Масштаб ОБЩИЙ на пару (иначе кламп большой страницы дал бы двум
        // почти одинаковым листам разный DPI и ложные отличия по всему краю);
        // общий канвас по большей странице, рендер от левого верхнего угла.
        var scale = ScaleFor(Math.Max(
            Math.Max(sizeA.WidthPoints, sizeA.HeightPoints),
            Math.Max(sizeB.WidthPoints, sizeB.HeightPoints)));
        var (wA, hA) = PixelSize(sizeA, scale);
        var (wB, hB) = PixelSize(sizeB, scale);
        var width = Math.Max(wA, wB);
        var height = Math.Max(hA, hB);

        var imageA = await _first.RenderPageAsync(pair.Left, wA, hA, 0, ct).ConfigureAwait(false);
        var imageB = await _second.RenderPageAsync(pair.Right, wB, hB, 0, ct).ConfigureAwait(false);
        var canvasA = ToCanvas(imageA, width, height);
        var canvasB = ToCanvas(imageB, width, height);

        // При размерах в пределах допуска (< 1 pt) кромка канваса за меньшей
        // страницей — это разница округления, а не контента: она не считается.
        var compareWidth = sizeMismatch ? width : Math.Min(wA, wB);
        var compareHeight = sizeMismatch ? height : Math.Min(hA, hB);

        byte[]? mask = null;
        long diffCount = 0;
        for (var y = 0; y < compareHeight; y++)
        {
            ct.ThrowIfCancellationRequested();
            var rowStart = y * width;
            // Документы обычно отличаются лишь несколькими строками.
            // При любом несовпадении остаётся прежний допуск по трём каналам.
            if (canvasA.AsSpan(rowStart * 4, compareWidth * 4)
                .SequenceEqual(canvasB.AsSpan(rowStart * 4, compareWidth * 4)))
                continue;
            for (var x = 0; x < compareWidth; x++)
            {
                var o = (rowStart + x) * 4;
                var delta = Math.Abs(canvasA[o] - canvasB[o]) +
                            Math.Abs(canvasA[o + 1] - canvasB[o + 1]) +
                            Math.Abs(canvasA[o + 2] - canvasB[o + 2]);
                if (delta > ChannelTolerance)
                {
                    diffCount++;
                    if (keepImages)
                    {
                        mask ??= new byte[width * height];
                        mask[rowStart + x] = 1;
                    }
                }
            }
        }

        var infoResult = new PageCompareInfo(
            pageIndex, false, false, sizeMismatch,
            diffCount * 100.0 / (compareWidth * (long)compareHeight), diffCount)
            { FirstIndex = pair.Left, SecondIndex = pair.Right, Moved = pair.Moved };
        if (!keepImages)
            return (infoResult, null);
        return (infoResult, new PageCompareImages(
            new RenderedPageImage(width, height, width * 4, canvasA),
            new RenderedPageImage(width, height, width * 4, canvasB),
            diffCount > PageCompareInfo.DiffPixelThreshold ? mask : null, width, height));
    }

    private static double ScaleFor(double maxSidePoints) =>
        Math.Min(RenderDpi / 72.0, MaxCompareSide / Math.Max(1.0, maxSidePoints));

    private static (int Width, int Height) PixelSize(PdfPageDescriptor size, double scale) =>
        (Math.Max(1, (int)Math.Round(size.WidthPoints * scale)),
         Math.Max(1, (int)Math.Round(size.HeightPoints * scale)));

    /// <summary>Растр страницы на белом канвасе большего размера (от левого верхнего угла).</summary>
    private static byte[] ToCanvas(RenderedPageImage image, int width, int height)
    {
        if (image.PixelWidth == width && image.PixelHeight == height && image.Stride == width * 4)
            return image.Bgra;
        var canvas = new byte[width * height * 4];
        Array.Fill(canvas, (byte)0xFF);
        for (var y = 0; y < image.PixelHeight; y++)
            Array.Copy(image.Bgra, y * image.Stride, canvas, y * width * 4, image.PixelWidth * 4);
        return canvas;
    }

    public async ValueTask DisposeAsync()
    {
        await _first.DisposeAsync().ConfigureAwait(false);
        await _second.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Детект ЗАЯВЛЕННОГО соответствия PDF/A по XMP-метаданным (pdfaid:part /
/// pdfaid:conformance). Это именно заявление автора файла: полная валидация
/// PDF/A требует стороннего валидатора и здесь не выполняется.
/// </summary>
public static class PdfAClaimDetector
{
    public static string? DetectClaim(string filePath)
    {
        // XMP лежит близко к началу или к концу файла — читаем до 4 МиБ с
        // каждой стороны, не загружая гигантский файл целиком. Инкрементальные
        // сохранения дописываются в КОНЕЦ, поэтому побеждает заявление из
        // хвоста (мёртвый пакет старой ревизии в голове не должен «воскресать»).
        const int window = 4 * 1024 * 1024;
        using var stream = File.OpenRead(filePath);
        var headLength = (int)Math.Min(stream.Length, window);
        var head = new byte[headLength];
        stream.ReadExactly(head, 0, headLength);
        var headClaim = ScanLast(head);
        if (stream.Length <= window)
            return headClaim;

        stream.Seek(-window, SeekOrigin.End);
        var tail = new byte[window];
        stream.ReadExactly(tail, 0, window);
        return ScanLast(tail) ?? headClaim;
    }

    private static string? ScanLast(byte[] bytes)
    {
        var text = System.Text.Encoding.Latin1.GetString(bytes);
        // Обе формы XMP: атрибут (кавычки любые, пробелы вокруг «=») и элемент.
        var parts = System.Text.RegularExpressions.Regex.Matches(text,
            @"pdfaid:part(?:>\s*|\s*=\s*[""'])(\d)");
        if (parts.Count == 0)
            return null;
        var part = parts[^1];
        var conformances = System.Text.RegularExpressions.Regex.Matches(text,
            @"pdfaid:conformance(?:>\s*|\s*=\s*[""'])([ABUab])");
        // Соответствие берётся из того же (последнего) пакета — ближайшее
        // вхождение после последнего part, иначе последнее вообще.
        var conformance = conformances
            .LastOrDefault(m => m.Index > part.Index) ?? conformances.LastOrDefault();
        return conformance != null
            ? $"PDF/A-{part.Groups[1].Value}{conformance.Groups[1].Value.ToUpperInvariant()}"
            : $"PDF/A-{part.Groups[1].Value}";
    }
}
