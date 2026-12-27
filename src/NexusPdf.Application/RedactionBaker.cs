using NexusPdf.Pdf.Abstractions;
using NexusPdf.Pdf.Abstractions.TextBlocks;

namespace NexusPdf.Application;

/// <summary>
/// Применение вымарок при сохранении: страница с <see cref="RedactionDraft"/>
/// рендерится в высоком разрешении, области закрашиваются чёрным ПО РАСТРУ,
/// и в композиции страница заменяется на чисто растровую. Исходные текст,
/// векторы, изображения и аннотации такой страницы в результат НЕ попадают.
///
/// Конвейер: промежуточный PDF вымарываемых страниц БЕЗ добавочных поворотов
/// и с УЖЕ применёнными удалениями аннотаций → рендер → закраска (края с
/// запасом в пиксель) → растровый PDF. Замена получает исходные
/// ExtraQuarterTurns и carried-оверлеи с их PlacedRotation — компоновка сама
/// доворачивает и ремапит их штатным путём (углы картинок/OCR не теряются).
/// Слова OCR-слоя, пересекающие вымарку, ОТБРАСЫВАЮТСЯ — иначе вымаранный
/// текст вернулся бы невидимым слоем поверх чёрного.
/// </summary>
public static class RedactionBaker
{
    private const double RenderDpi = 250.0;
    private const int MaxRenderSide = 6000;

    public sealed record BakeResult(
        IReadOnlyList<ComposedPage> Composition,
        int RedactedPages,
        IAsyncDisposable? TempSource,
        string? TempPath) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            if (TempSource != null)
                await TempSource.DisposeAsync().ConfigureAwait(false);
            if (TempPath != null)
            {
                try { File.Delete(TempPath); } catch { /* лучшая попытка */ }
            }
        }
    }

    /// <summary>Требует ли страница растеризации: вымарывание или стирание области.</summary>
    internal static bool NeedsRaster(PageOverlay overlay) =>
        overlay is RedactionDraft or RegionEraseDraft;

    public static bool HasRedactions(IReadOnlyList<ComposedPage> composition) =>
        composition.Any(p => p.Overlays?.Any(NeedsRaster) == true);

    /// <summary>
    /// Возвращает композицию, где страницы с вымарками заменены растровыми.
    /// Возвращённый объект держит временный источник — освобождать (await
    /// using) ПОСЛЕ компоновки результата.
    /// </summary>
    public static async Task<BakeResult> BakeAsync(
        IPdfRenderEngine engine, OpenedDocument document,
        IReadOnlyList<ComposedPage> composition, CancellationToken ct)
    {
        var redactedIndices = new List<int>();
        for (var i = 0; i < composition.Count; i++)
        {
            if (composition[i].Overlays?.Any(NeedsRaster) == true)
                redactedIndices.Add(i);
        }
        if (redactedIndices.Count == 0)
            return new BakeResult(composition, 0, null, null);

        // Промежуточный PDF: вымарываемые страницы БЕЗ добавочного поворота,
        // БЕЗ оверлеев, но с применёнными удалениями аннотаций — иначе
        // помеченная к удалению аннотация «воскресла» бы в растре. Так же до
        // растра уходят прежние объекты изменённых и удалённых текстовых
        // блоков: удалённый блок иначе остался бы в файле картинкой.
        var prePath = TempFile("pre");
        var specs = new List<ImagePageSpec>(redactedIndices.Count);
        // Правки, поверх которых позже легла вымарка или стирание, уходят в
        // растр вместе со страницей: перенесённые поверх растра, они оставили
        // бы вымаранный текст в файле.
        var burned = redactedIndices.ToDictionary(i => i, i => Burned(composition[i]));
        try
        {
            var prePages = redactedIndices
                .Select(i => (Page: composition[i], Burned: burned[i]))
                .Select(p => new ComposedPage(p.Page.Source, p.Page.SourcePageIndex, 0,
                    PreOverlays(p.Page, p.Burned), p.Page.RemovedAnnotations))
                .ToList();
            await engine.ComposeAsync(prePages, prePath, ct).ConfigureAwait(false);

            var preHandle = await engine.OpenAsync(prePath, null, ct).ConfigureAwait(false);
            await using (preHandle.ConfigureAwait(false))
            {
                for (var k = 0; k < redactedIndices.Count; k++)
                {
                    ct.ThrowIfCancellationRequested();
                    var page = composition[redactedIndices[k]];
                    // Размер — из снимка промежуточного файла (не из живой модели).
                    var size = preHandle.Info.Pages[k];
                    var scale = Math.Min(RenderDpi / 72.0,
                        MaxRenderSide / Math.Max(size.WidthPoints, size.HeightPoints));
                    var width = Math.Max(1, (int)Math.Round(size.WidthPoints * scale));
                    var height = Math.Max(1, (int)Math.Round(size.HeightPoints * scale));

                    var image = await preHandle.RenderPageAsync(k, width, height, 0, ct).ConfigureAwait(false);
                    var bgra = (byte[])image.Bgra.Clone();
                    foreach (var rect in RedactionRects(page, size))
                    {
                        FillBlack(bgra, width, height, image.Stride, scale, rect);
                    }
                    foreach (var erase in EraseRects(page, size))
                    {
                        // Стирание — тем же цветом, что и бумага вокруг: место
                        // строки должно стать пустым, а не чёрным.
                        FillColor(bgra, width, height, image.Stride, scale, erase);
                    }
                    specs.Add(new ImagePageSpec(bgra, width, height, size.WidthPoints, size.HeightPoints));
                }
            }
        }
        finally
        {
            try { File.Delete(prePath); } catch { /* лучшая попытка */ }
        }

        var rasterPath = TempFile("raster");
        IPdfDocumentHandle rasterHandle;
        try
        {
            await engine.CreateImageDocumentAsync(specs, rasterPath, ct).ConfigureAwait(false);
            rasterHandle = await engine.OpenAsync(rasterPath, null, ct).ConfigureAwait(false);
        }
        catch
        {
            try { File.Delete(rasterPath); } catch { /* лучшая попытка */ }
            throw;
        }

        try
        {
            var patched = new List<ComposedPage>(composition);
            for (var k = 0; k < redactedIndices.Count; k++)
            {
                var index = redactedIndices[k];
                var page = composition[index];
                var size = specs[k];
                // Оверлеи переносятся КАК ЕСТЬ (PlacedRotation сохранён), а
                // замена получает исходный поворот: компоновка сама ремапит
                // координаты и углы штатным OverlayDisplayMapper'ом.
                var carried = CarryOverlays(page, new PdfPageDescriptor(size.WidthPoints, size.HeightPoints), burned[index]);
                patched[index] = new ComposedPage(
                    rasterHandle, k, page.ExtraQuarterTurns,
                    carried.Count > 0 ? carried : null);
            }
            return new BakeResult(patched, redactedIndices.Count, rasterHandle, rasterPath);
        }
        catch
        {
            await rasterHandle.DisposeAsync().ConfigureAwait(false);
            try { File.Delete(rasterPath); } catch { /* лучшая попытка */ }
            throw;
        }
    }

    /// <summary>
    /// Что пишется в промежуточную страницу до растра: снятие прежних объектов
    /// изменённых и удалённых блоков и абзацев, а правки, накрытые более
    /// поздней вымаркой или стиранием, — целиком, в прежнем порядке.
    /// </summary>
    private static IReadOnlyList<PageOverlay>? PreOverlays(ComposedPage page, HashSet<PageOverlay> burned)
    {
        var result = new List<PageOverlay>();
        foreach (var overlay in page.Overlays ?? [])
        {
            if (burned.Contains(overlay))
                result.Add(overlay);
            else if (overlay is TextBlockReplacement block)
                result.Add(new TextBlockReplacement(block.BlockId, null));
            else if (overlay is TextParagraphReplacement paragraph)
                result.Add(new TextParagraphReplacement(paragraph.Objects, null));
        }
        return result.Count > 0 ? result : null;
    }

    /// <summary>
    /// Что уходит в растр вместе со страницей. До вымарки — все правки, без
    /// расчёта рамок: ошибка в оценке места оставила бы вымаранный текст в
    /// файле. После вымарки — замены абзацев и блоков, которые она задевает:
    /// они рисуются в слое содержимого, под вымаркой. До стирания — только
    /// задетые им правки (с запасом в 1 пт; неизвестная рамка — задета).
    /// Остальное добавленное позже остаётся поверх, как его и видел человек.
    /// Слой OCR не запекается: его слова отбрасываются по вымаркам.
    /// </summary>
    private static HashSet<PageOverlay> Burned(ComposedPage page)
    {
        var burned = new HashSet<PageOverlay>(ReferenceEqualityComparer.Instance);
        var overlays = page.Overlays ?? [];
        var info = page.Source.Info.Pages[page.SourcePageIndex];
        for (var i = 0; i < overlays.Count; i++)
        {
            if (!NeedsRaster(overlays[i]))
                continue;
            var cut = Footprint(overlays[i], info);
            for (var j = 0; j < i; j++)
            {
                if (overlays[j] is RedactionDraft or RegionEraseDraft or OcrTextLayerOverlay) continue;
                if (overlays[i] is RedactionDraft || cut is not { } area ||
                    Footprint(overlays[j], info) is not { } box || Overlap(box, area, margin: 1))
                    burned.Add(overlays[j]);
            }
            // Замена абзаца или блока рисуется в слое содержимого — вымарка на
            // экране лежит поверх неё, даже если добавлена раньше. Её текст
            // (а в нём — вымаранные слова) тоже уходит под чёрное.
            if (overlays[i] is not RedactionDraft) continue;
            for (var j = i + 1; j < overlays.Count; j++)
            {
                if (overlays[j] is not (TextParagraphReplacement or TextBlockReplacement)) continue;
                if (cut is not { } area || Footprint(overlays[j], info) is not { } box || Overlap(box, area, margin: 1))
                    burned.Add(overlays[j]);
            }
        }
        return burned;
    }

    /// <summary>Описанная рамка правки в неповёрнутой рамке страницы (у повёрнутого блока — по углам).</summary>
    private static OverlayBox? Footprint(PageOverlay overlay, PdfPageDescriptor size)
    {
        var (mapped, _) = OverlayDisplayMapper.ToFrame(overlay, 0, size.WidthPoints, size.HeightPoints);
        if (mapped is RegionEraseDraft erase)
            return new OverlayBox(erase.XPt, erase.YPt, erase.WidthPt, erase.HeightPt);
        if (mapped is RedactionDraft redaction)
            return new OverlayBox(redaction.XPt, redaction.YPt, redaction.WidthPt, redaction.HeightPt);
        var block = mapped switch
        {
            TextBlockOverlay b => b,
            TextBlockReplacement { NewBlock: { } b } => b,
            TextParagraphReplacement { NewBlock: { } b } => b,
            _ => null,
        };
        if (block is { RotationDegrees: not 0 })
        {
            var a = block.RotationDegrees * Math.PI / 180;
            var (cx, cy) = (block.XPt + block.WidthPt / 2, block.YPt + block.HeightPt / 2);
            var corners = new[] { (-1.0, -1.0), (1.0, -1.0), (1.0, 1.0), (-1.0, 1.0) }
                .Select(c => (X: cx + c.Item1 * block.WidthPt / 2 * Math.Cos(a) - c.Item2 * block.HeightPt / 2 * Math.Sin(a),
                              Y: cy + c.Item1 * block.WidthPt / 2 * Math.Sin(a) + c.Item2 * block.HeightPt / 2 * Math.Cos(a)))
                .ToList();
            var (left, top) = (corners.Min(c => c.X), corners.Min(c => c.Y));
            return new OverlayBox(left, top, corners.Max(c => c.X) - left, corners.Max(c => c.Y) - top);
        }
        return OverlayGeometry.BoundsOf(mapped);
    }

    private static bool Overlap(OverlayBox a, OverlayBox b, double margin) =>
        a.XPt - margin < b.XPt + b.WidthPt && b.XPt - margin < a.XPt + a.WidthPt &&
        a.YPt - margin < b.YPt + b.HeightPt && b.YPt - margin < a.YPt + a.HeightPt;

    /// <summary>Вымарки страницы в НЕповёрнутой рамке (растр рендерится без добавочного поворота).</summary>
    private static List<RedactionDraft> RedactionRects(ComposedPage page, PdfPageDescriptor size)
    {
        var rects = new List<RedactionDraft>();
        foreach (var overlay in page.Overlays!)
        {
            if (overlay is not RedactionDraft draft)
                continue;
            var (mapped, _) = OverlayDisplayMapper.ToFrame(
                draft, 0, size.WidthPoints, size.HeightPoints);
            rects.Add((RedactionDraft)mapped);
        }
        return rects;
    }

    /// <summary>Стирания страницы в НЕповёрнутой рамке (растр рендерится без добавочного поворота).</summary>
    private static List<RegionEraseDraft> EraseRects(ComposedPage page, PdfPageDescriptor size)
    {
        var rects = new List<RegionEraseDraft>();
        foreach (var overlay in page.Overlays!)
        {
            if (overlay is not RegionEraseDraft draft)
                continue;
            var (mapped, _) = OverlayDisplayMapper.ToFrame(
                draft, 0, size.WidthPoints, size.HeightPoints);
            rects.Add((RegionEraseDraft)mapped);
        }
        return rects;
    }

    /// <summary>
    /// Оверлеи, переносимые на растровую замену: вымарки потребляются здесь;
    /// из OCR-слоя отбрасываются слова, пересекающие вымарку — иначе
    /// вымаранный текст вернулся бы НЕВИДИМЫМ, но копируемым слоем.
    /// </summary>
    private static List<PageOverlay> CarryOverlays(ComposedPage page, PdfPageDescriptor size, HashSet<PageOverlay> burned)
    {
        var rects = RedactionRects(page, size);
        // Стирание цветом бумаги тоже уничтожает содержимое. Иначе невидимый
        // слой вернул бы стёртые слова при открытии сохранённого документа.
        rects.AddRange(EraseRects(page, size).Select(e => new RedactionDraft(e.XPt, e.YPt, e.WidthPt, e.HeightPt)));
        var carried = new List<PageOverlay>();
        foreach (var overlay in page.Overlays!)
        {
            if (burned.Contains(overlay))
                continue; // уже в растре, под вымаркой
            switch (overlay)
            {
                case RedactionDraft:
                case RegionEraseDraft:
                    break; // применены растром
                case TextBlockReplacement replacement:
                    // Прежние объекты сняты до растра; новая версия ложится
                    // поверх него текстом, как остальные добавленные блоки.
                    if (replacement.NewBlock is { } newBlock)
                        carried.Add(newBlock with { BlockId = replacement.BlockId, PlacedRotation = replacement.PlacedRotation });
                    break;
                case TextParagraphReplacement paragraph:
                    // Объекты абзаца сняты до растра; блок ложится поверх него.
                    if (paragraph.NewBlock is { } paragraphBlock)
                        carried.Add(paragraphBlock with { PlacedRotation = paragraph.PlacedRotation });
                    break;
                case OcrTextLayerOverlay ocr:
                {
                    // Слова и вымарки приводятся к одной (неповёрнутой) рамке.
                    var (mappedOverlay, _) = OverlayDisplayMapper.ToFrame(
                        ocr, 0, size.WidthPoints, size.HeightPoints);
                    var mappedWords = ((OcrTextLayerOverlay)mappedOverlay).Words;
                    var survivors = new List<OcrWordBox>();
                    for (var i = 0; i < ocr.Words.Count; i++)
                    {
                        if (!IntersectsAny(mappedWords[i], rects))
                            survivors.Add(ocr.Words[i]);
                    }
                    if (survivors.Count > 0)
                        carried.Add(ocr with { Words = survivors });
                    break;
                }
                default:
                    carried.Add(overlay);
                    break;
            }
        }
        return carried;
    }

    // Для поиска не нужен растр 300 dpi. На пустой странице остаются ровно
    // переносимые надписи и слова OCR за пределами скрытых областей.
    internal static IReadOnlyList<PageOverlay> SurvivingText(ComposedPage page)
    {
        var size = page.Source.Info.Pages[page.SourcePageIndex];
        return CarryOverlays(page, size, Burned(page))
            .Where(o => o is TextOverlay or TextBlockOverlay or OcrEditableTextOverlay or OcrTextLayerOverlay)
            .ToArray();
    }

    private static bool IntersectsAny(OcrWordBox word, List<RedactionDraft> rects)
    {
        // Запас в 1 pt: слово, касающееся вымарки краем, тоже отбрасывается.
        const double margin = 1.0;
        foreach (var r in rects)
        {
            if (word.XPt < r.XPt + r.WidthPt + margin &&
                word.XPt + word.WidthPt > r.XPt - margin &&
                word.YPt < r.YPt + r.HeightPt + margin &&
                word.YPt + word.HeightPt > r.YPt - margin)
                return true;
        }
        return false;
    }

    private static string TempFile(string tag) =>
        Path.Combine(Path.GetTempPath(),
            $"NexusPdf-redact-{tag}-{Guid.NewGuid():N}.pdf");

    /// <summary>
    /// Закраска по абсолютным краям с запасом в пиксель: для вымарки края
    /// обязаны ПЕРЕКРЫВАТЬСЯ — частично накрытый пиксель с антиалиасным
    /// остатком контента недопустим.
    /// </summary>
    private static void FillBlack(
        byte[] bgra, int width, int height, int stride, double scale, RedactionDraft rect)
    {
        var x0 = Math.Clamp((int)Math.Floor(rect.XPt * scale) - 1, 0, width);
        var y0 = Math.Clamp((int)Math.Floor(rect.YPt * scale) - 1, 0, height);
        var x1 = Math.Clamp((int)Math.Ceiling((rect.XPt + rect.WidthPt) * scale) + 1, 0, width);
        var y1 = Math.Clamp((int)Math.Ceiling((rect.YPt + rect.HeightPt) * scale) + 1, 0, height);
        for (var row = y0; row < y1; row++)
        {
            var offset = row * stride + x0 * 4;
            for (var col = x0; col < x1; col++)
            {
                bgra[offset] = 0;
                bgra[offset + 1] = 0;
                bgra[offset + 2] = 0;
                bgra[offset + 3] = 0xFF;
                offset += 4;
            }
        }
    }

    /// <summary>
    /// Закраска области цветом бумаги. Запас в пиксель по краям — тот же, что
    /// у вымарывания: у букв есть выносные элементы, вылезающие за рамку строки.
    /// </summary>
    private static void FillColor(
        byte[] bgra, int width, int height, int stride, double scale, RegionEraseDraft rect)
    {
        var x0 = Math.Clamp((int)Math.Floor(rect.XPt * scale) - 1, 0, width);
        var y0 = Math.Clamp((int)Math.Floor(rect.YPt * scale) - 1, 0, height);
        var x1 = Math.Clamp((int)Math.Ceiling((rect.XPt + rect.WidthPt) * scale) + 1, 0, width);
        var y1 = Math.Clamp((int)Math.Ceiling((rect.YPt + rect.HeightPt) * scale) + 1, 0, height);

        var b = (byte)rect.FillArgb;
        var g = (byte)(rect.FillArgb >> 8);
        var r = (byte)(rect.FillArgb >> 16);
        for (var row = y0; row < y1; row++)
        {
            var offset = row * stride + x0 * 4;
            for (var col = x0; col < x1; col++)
            {
                bgra[offset] = b;
                bgra[offset + 1] = g;
                bgra[offset + 2] = r;
                bgra[offset + 3] = 0xFF;
                offset += 4;
            }
        }
    }
}
