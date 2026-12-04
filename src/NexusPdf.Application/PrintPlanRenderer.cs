using NexusPdf.Pdf.Abstractions;
using NexusPdf.Printing;

namespace NexusPdf.Application;

/// <summary>
/// Рисует лист плана печати. Один и тот же метод вызывают предпросмотр (низкий
/// DPI) и вывод на бумагу или в файл (высокий): «в окне одно, на бумаге другое»
/// исключено не договорённостью, а тем, что кода для второго варианта нет.
///
/// На принтер лист уходит векторами (<see cref="RecordSheetAsync"/>): та же
/// геометрия, но страницы — командами рисования, а не растром. Растр остаётся
/// для предпросмотра, вывода в файл, «печати как изображение» и страниц, которые
/// векторами не передать (режимы наложения, мягкие маски).
/// </summary>
public sealed class PrintPlanRenderer
{
    private readonly OpenedDocument _document;

    public PrintPlanRenderer(OpenedDocument document) => _document = document;

    /// <summary>Отрисованный лист: BGRA-буфер размером с физический лист.</summary>
    /// <param name="drawGuides">
    /// Нарисовать границу печатаемой области и отметить обрезанное содержимое.
    /// Только для предпросмотра: на бумагу и в файл направляющие не идут.
    /// </param>
    public async Task<RenderedPageImage> RenderSheetAsync(
        ComposedSheet composed, CancellationToken ct, bool drawGuides = false)
    {
        var stride = composed.WidthPx * 4;
        var buffer = new byte[stride * composed.HeightPx];
        // Бумага белая: без заливки лист был бы прозрачным, и на печати
        // получился бы чёрный фон в тех местах, где нет содержимого.
        Array.Fill(buffer, (byte)0xFF);

        foreach (var page in composed.Pages)
        {
            ct.ThrowIfCancellationRequested();
            if (page.ClipPx.IsEmpty) continue;

            var image = await RenderPlacedPageAsync(page, ct).ConfigureAwait(false);
            if (image == null) continue;

            Blit(image, page, buffer, stride, composed.WidthPx, composed.HeightPx);
        }

        // Метки рисуются ПОСЛЕ содержимого: линия реза, попавшая под страницу,
        // бесполезна — по ней нечего резать.
        DrawMarks(composed, buffer, stride);

        // Цветовой режим — предпоследним: он обязан захватить и содержимое, и
        // метки, иначе на сером листе метки остались бы цветными.
        ColorConversion.Apply(buffer, composed.Sheet.Color, composed.WidthPx);

        // Направляющие — последними и в цвете: это разметка предпросмотра, а не
        // содержимое листа, и обесцвечивать её вместе с ним нельзя — иначе на
        // сером листе она сольётся с текстом.
        if (drawGuides)
            DrawGuides(composed, buffer, stride);

        return new RenderedPageImage(composed.WidthPx, composed.HeightPx, stride, buffer);
    }

    /// <summary>
    /// Типографские метки и печатные наложения листа. Текстовые метки
    /// (подпись листа, наложение) рисуются простым растровым шрифтом: тянуть
    /// сюда полноценную типографику ради строки в углу листа незачем.
    /// </summary>
    private static void DrawMarks(ComposedSheet composed, byte[] buffer, int stride)
    {
        if (composed.Sheet.Marks.Count == 0) return;

        var scale = composed.Dpi / 72.0;
        foreach (var mark in composed.Sheet.Marks)
        {
            var x = (int)Math.Round(mark.AreaPt.XPt * scale);
            var y = (int)Math.Round(mark.AreaPt.YPt * scale);
            var w = (int)Math.Round(mark.AreaPt.WidthPt * scale);
            var h = (int)Math.Round(mark.AreaPt.HeightPt * scale);

            switch (mark.Kind)
            {
                case "crop":
                case "trim":
                case "bleed":
                case "fold":
                case "cut":
                    // Штрих: нулевая ширина или высота означает линию.
                    DrawLine(buffer, stride, composed.WidthPx, composed.HeightPx,
                        x, y, x + Math.Max(w, 0), y + Math.Max(h, 0), 0, 0, 0);
                    break;

                case "registration":
                    DrawLine(buffer, stride, composed.WidthPx, composed.HeightPx,
                        x, y + h / 2, x + w, y + h / 2, 0, 0, 0);
                    DrawLine(buffer, stride, composed.WidthPx, composed.HeightPx,
                        x + w / 2, y, x + w / 2, y + h, 0, 0, 0);
                    break;

                case "page-info":
                case "overlay":
                case "tile-label":
                    if (!string.IsNullOrEmpty(mark.Text))
                        TinyFont.Draw(buffer, stride, composed.WidthPx, composed.HeightPx,
                            mark.Text!, x, y, Math.Max(1, (int)Math.Round(h / 7.0)));
                    break;
            }
        }
    }

    private static void DrawLine(
        byte[] buffer, int stride, int width, int height,
        int x0, int y0, int x1, int y1, byte b, byte g, byte r)
    {
        var dx = Math.Abs(x1 - x0);
        var dy = Math.Abs(y1 - y0);
        var steps = Math.Max(dx, dy);
        if (steps == 0) steps = 1;

        for (var i = 0; i <= steps; i++)
        {
            var x = x0 + (x1 - x0) * i / steps;
            var y = y0 + (y1 - y0) * i / steps;
            if (x < 0 || y < 0 || x >= width || y >= height) continue;
            var offset = y * stride + x * 4;
            buffer[offset] = b;
            buffer[offset + 1] = g;
            buffer[offset + 2] = r;
        }
    }

    /// <summary>
    /// Направляющие предпросмотра: серая рамка печатаемой области и красная —
    /// вокруг обрезанного содержимого. Без них пользователь узнаёт про поля
    /// принтера уже по испорченному листу.
    /// </summary>
    private static void DrawGuides(ComposedSheet composed, byte[] buffer, int stride)
    {
        DrawDashedRect(buffer, stride, composed.WidthPx, composed.HeightPx,
            composed.PrintableAreaPx, b: 190, g: 190, r: 190, dash: 6);

        foreach (var page in composed.Pages)
        {
            if (!page.Source.IsClipped) continue;
            DrawDashedRect(buffer, stride, composed.WidthPx, composed.HeightPx,
                page.ClipPx, b: 38, g: 38, r: 220, dash: 4);
        }
    }

    private static void DrawDashedRect(
        byte[] buffer, int stride, int width, int height,
        RectPx rect, byte b, byte g, byte r, int dash)
    {
        if (rect.IsEmpty) return;

        void Dot(int x, int y, int step)
        {
            if (x < 0 || y < 0 || x >= width || y >= height) return;
            if (step % (dash * 2) >= dash) return; // пропуск — из этого и получается пунктир
            var offset = y * stride + x * 4;
            buffer[offset] = b;
            buffer[offset + 1] = g;
            buffer[offset + 2] = r;
        }

        var right = Math.Min(rect.Right, width) - 1;
        var bottom = Math.Min(rect.Bottom, height) - 1;
        for (var x = Math.Max(0, rect.X); x <= right; x++)
        {
            Dot(x, rect.Y, x);
            Dot(x, bottom, x);
        }
        for (var y = Math.Max(0, rect.Y); y <= bottom; y++)
        {
            Dot(rect.X, y, y);
            Dot(right, y, y);
        }
    }

    /// <summary>
    /// Растр одной размещённой страницы. Для плаката берётся кусок страницы,
    /// поэтому рендерится вся страница в увеличенном масштабе, а нужный кусок
    /// вырезается: сдвига «отрендерить сразу область» у движка нет.
    /// </summary>
    private async Task<RenderedPageImage?> RenderPlacedPageAsync(ComposedPagePx page, CancellationToken ct)
    {
        var placed = page.Source;
        var logicalIndex = placed.SourcePageIndex;
        if (logicalIndex < 0 || logicalIndex >= _document.Session.Model.Pages.Count)
            return null;

        var (full, src) = Rotated(logicalIndex, placed);

        var takesWholePage =
            src.XPt <= 0.01 && src.YPt <= 0.01 &&
            src.WidthPt >= full.WidthPt - 0.01 &&
            src.HeightPt >= full.HeightPt - 0.01;

        if (takesWholePage)
        {
            return await RenderWholeAsync(logicalIndex, placed,
                page.RenderWidthPx, page.RenderHeightPx, ct).ConfigureAwait(false);
        }

        // Кусок страницы: масштаб тот же, что у целого листа, поэтому полный
        // растр во столько же раз больше, во сколько страница больше куска.
        var scaleX = page.RenderWidthPx / Math.Max(1.0, src.WidthPt);
        var scaleY = page.RenderHeightPx / Math.Max(1.0, src.HeightPt);
        var fullWidthPx = (int)Math.Round(full.WidthPt * scaleX);
        var fullHeightPx = (int)Math.Round(full.HeightPt * scaleY);

        // Предохранитель от гигантских промежуточных растров у плаката.
        const int MaxIntermediateSide = 12000;
        if (fullWidthPx > MaxIntermediateSide || fullHeightPx > MaxIntermediateSide)
        {
            var reduce = (double)MaxIntermediateSide / Math.Max(fullWidthPx, fullHeightPx);
            fullWidthPx = (int)Math.Round(fullWidthPx * reduce);
            fullHeightPx = (int)Math.Round(fullHeightPx * reduce);
            scaleX *= reduce;
            scaleY *= reduce;
        }

        var whole = await RenderWholeAsync(logicalIndex, placed,
            Math.Max(1, fullWidthPx), Math.Max(1, fullHeightPx), ct).ConfigureAwait(false);
        if (whole == null) return null;

        return Crop(whole,
            (int)Math.Round(src.XPt * scaleX),
            (int)Math.Round(src.YPt * scaleY),
            page.RenderWidthPx, page.RenderHeightPx);
    }

    private Task<RenderedPageImage> RenderWholeAsync(
        int logicalIndex, PlacedPage placed, int widthPx, int heightPx, CancellationToken ct)
    {
        return _document.RenderLogicalPageForPrintAsync(
            logicalIndex, widthPx, heightPx, QuarterTurns(placed), ContentOptionsOf(placed), ct);
    }

    /// <summary>
    /// Добавочный поворот страницы на листе, четвертями по часовой. Раскладка
    /// поворачивает страницу, когда так она крупнее (две страницы на листе) или
    /// когда поворот задан явно, и место на листе уже повёрнуто — рисовать
    /// страницу надо повёрнутой, а не растягивать по чужим пропорциям.
    /// </summary>
    private static int QuarterTurns(PlacedPage placed) => ((placed.RotationDegrees / 90 % 4) + 4) % 4;

    /// <summary>
    /// Размер страницы и выбранная область после добавочного поворота раскладки.
    /// SourceRectPt задана в собственных координатах страницы, а на лист
    /// попадает уже повёрнутой — сравнивать и вырезать надо в повёрнутых.
    /// </summary>
    private (SizePt Size, RectPt Source) Rotated(int logicalIndex, PlacedPage placed)
    {
        var size = _document.GetLogicalPageSize(logicalIndex);
        double w = size.WidthPoints, h = size.HeightPoints;
        var s = placed.SourceRectPt;
        return QuarterTurns(placed) switch
        {
            // По часовой: точка (x, y) переходит в (h − y, x).
            1 => (new SizePt(h, w), new RectPt(h - s.YPt - s.HeightPt, s.XPt, s.HeightPt, s.WidthPt)),
            2 => (new SizePt(w, h), new RectPt(w - s.XPt - s.WidthPt, h - s.YPt - s.HeightPt, s.WidthPt, s.HeightPt)),
            3 => (new SizePt(h, w), new RectPt(s.YPt, w - s.XPt - s.WidthPt, s.HeightPt, s.WidthPt)),
            _ => (new SizePt(w, h), s),
        };
    }

    /// <summary>Почему последний лист не удалось записать векторами (для журнала).</summary>
    public string? LastRasterReason { get; private set; }

    /// <summary>
    /// Лист для векторной печати: каждая страница — командами рисования в
    /// координатах листа. null — лист надо печатать растром: страница помечена
    /// «как изображение» или содержит то, что векторами не передать; причина —
    /// в <see cref="LastRasterReason"/>.
    /// </summary>
    /// <param name="dpi">Разрешение принтера: под него готовятся картинки и градиенты.</param>
    public async Task<VectorSheet?> RecordSheetAsync(SheetPlan sheet, double dpi, CancellationToken ct)
    {
        LastRasterReason = null;
        var pages = new List<VectorSheetPage>(sheet.Pages.Count);
        foreach (var placed in sheet.Pages)
        {
            ct.ThrowIfCancellationRequested();
            if (placed.Raster != RasterReason.None)
            {
                LastRasterReason = placed.Raster.ToString();
                return null;
            }
            var clip = placed.ClipRectPt;
            var logicalIndex = placed.SourcePageIndex;
            if (clip.WidthPt <= 0 || clip.HeightPt <= 0
                || logicalIndex < 0 || logicalIndex >= _document.Session.Model.Pages.Count)
                continue;

            var (_, source) = Rotated(logicalIndex, placed);
            var drawing = await _document.RecordLogicalPageForPrintAsync(
                logicalIndex, QuarterTurns(placed), ContentOptionsOf(placed),
                ToSheet(source, placed.TargetRectPt), dpi, ct)
                .ConfigureAwait(false);
            if (drawing.RasterReason != null)
            {
                LastRasterReason = drawing.RasterReason;
                return null;
            }
            pages.Add(new VectorSheetPage(clip, drawing));
        }
        return new VectorSheet(sheet, pages);
    }

    /// <summary>
    /// Лист для файла раскладки: страницы документа векторами (PDF-устройство
    /// движка, текст остаётся текстом) и метки поверх. null — лист сохраняется
    /// картинкой, как прежде: «печатать как изображение», только низкое
    /// качество печати, а также оттенки серого и ч/б — их считает программа.
    /// </summary>
    public SheetSpec? DescribeSheetForFile(SheetPlan sheet)
    {
        if (sheet.Color is ColorMode.Grayscale or ColorMode.Monochrome)
            return null;
        var pages = new List<SheetPageSpec>(sheet.Pages.Count);
        foreach (var placed in sheet.Pages)
        {
            if (placed.Raster != RasterReason.None)
                return null;
            var clip = placed.ClipRectPt;
            var logicalIndex = placed.SourcePageIndex;
            if (clip.WidthPt <= 0 || clip.HeightPt <= 0
                || logicalIndex < 0 || logicalIndex >= _document.Session.Model.Pages.Count)
                continue;

            var (_, source) = Rotated(logicalIndex, placed);
            pages.Add(_document.SheetPageFor(logicalIndex, QuarterTurns(placed), ContentOptionsOf(placed),
                ToSheet(source, placed.TargetRectPt), clip.XPt, clip.YPt, clip.WidthPt, clip.HeightPt));
        }
        return new SheetSpec(sheet.PaperSizePt.WidthPt, sheet.PaperSizePt.HeightPt, pages, MarksDrawing(sheet));
    }

    /// <summary>Метки листа записью: линии — обводками, подписи — клетками того же шрифта 5×7, что на растре.</summary>
    private static VectorDrawing? MarksDrawing(SheetPlan sheet)
    {
        if (sheet.Marks.Count == 0)
            return null;
        var drawing = new VectorDrawing();
        var pen = new VectorStrokeStyle(0.5f, VectorLineCap.Butt, VectorLineCap.Butt, VectorLineCap.Butt,
            VectorLineJoin.Miter, 10, null, 0);
        void Line(double x0, double y0, double x1, double y1) => drawing.Ops.Add(new VectorStroke(
            new VectorPath([VectorVerb.Move, VectorVerb.Line], [(float)x0, (float)y0, (float)x1, (float)y1]),
            VectorMatrix.Identity, pen, 0xFF000000));

        foreach (var mark in sheet.Marks)
        {
            var a = mark.AreaPt;
            switch (mark.Kind)
            {
                case "crop":
                case "trim":
                case "bleed":
                case "fold":
                case "cut":
                    Line(a.XPt, a.YPt, a.XPt + Math.Max(a.WidthPt, 0), a.YPt + Math.Max(a.HeightPt, 0));
                    break;
                case "registration":
                    Line(a.XPt, a.YPt + a.HeightPt / 2, a.XPt + a.WidthPt, a.YPt + a.HeightPt / 2);
                    Line(a.XPt + a.WidthPt / 2, a.YPt, a.XPt + a.WidthPt / 2, a.YPt + a.HeightPt);
                    break;
                case "page-info":
                case "overlay":
                case "tile-label":
                    if (string.IsNullOrEmpty(mark.Text) || a.HeightPt <= 0)
                        break;
                    var size = a.HeightPt / 7.0;
                    var verbs = new List<VectorVerb>();
                    var coords = new List<float>();
                    foreach (var (x, y) in TinyFont.Cells(mark.Text!, a.XPt, a.YPt, size, sheet.PaperSizePt.WidthPt))
                    {
                        verbs.AddRange([VectorVerb.Move, VectorVerb.Line, VectorVerb.Line, VectorVerb.Line, VectorVerb.Close]);
                        coords.AddRange([(float)x, (float)y, (float)(x + size), (float)y,
                            (float)(x + size), (float)(y + size), (float)x, (float)(y + size)]);
                    }
                    if (verbs.Count > 0)
                        drawing.Ops.Add(new VectorFill(new VectorPath([.. verbs], [.. coords]),
                            VectorMatrix.Identity, false, 0xFF404040));
                    break;
            }
        }
        return drawing.Ops.Count == 0 ? null : drawing;
    }

    /// <summary>
    /// Повёрнутая страница (пункты) → лист: выбранная область ложится в место
    /// на листе — то же соответствие, что у растра листа.
    /// </summary>
    private static VectorMatrix ToSheet(RectPt src, RectPt target)
    {
        var sx = target.WidthPt / Math.Max(1e-6, src.WidthPt);
        var sy = target.HeightPt / Math.Max(1e-6, src.HeightPt);
        return new VectorMatrix(sx, 0, 0, sy, target.XPt - src.XPt * sx, target.YPt - src.YPt * sy);
    }

    /// <summary>
    /// Политики плана → состав растра.
    ///
    /// Аннотации и поля решаются РАЗДЕЛЬНО: поле формы — это тоже аннотация, но
    /// «печатать без полей» не должно заодно убирать комментарии. Раньше обе
    /// политики сводились к одному content-only рендеру, и снятая галочка полей
    /// молча уносила с листа всю разметку.
    /// </summary>
    internal static PrintContentOptions ContentOptionsOf(PlacedPage placed)
    {
        if (placed.Annotations == AnnotationPolicy.DocumentOnly)
            return PrintContentOptions.DocumentOnly;

        return new PrintContentOptions(
            IncludeAnnotations: true,
            // «Все видимые» — это осознанный выбор напечатать и то, что автор
            // пометил как экранное; по умолчанию соблюдается флаг Print.
            OnlyPrintableAnnotations: placed.Annotations != AnnotationPolicy.AllVisibleAnnotations,
            IncludeFormFields: placed.Forms == FormPolicy.WithValues);
    }

    private static RenderedPageImage Crop(RenderedPageImage source, int x, int y, int width, int height)
    {
        var stride = width * 4;
        var buffer = new byte[stride * height];
        Array.Fill(buffer, (byte)0xFF);

        for (var row = 0; row < height; row++)
        {
            var sourceRow = y + row;
            if (sourceRow < 0 || sourceRow >= source.PixelHeight) continue;

            var copyX = Math.Max(0, x);
            var copyWidth = Math.Min(width - (copyX - x), source.PixelWidth - copyX);
            if (copyWidth <= 0) continue;

            Buffer.BlockCopy(
                source.Bgra, sourceRow * source.Stride + copyX * 4,
                buffer, row * stride + (copyX - x) * 4,
                copyWidth * 4);
        }
        return new RenderedPageImage(width, height, stride, buffer);
    }

    /// <summary>
    /// Переносит растр страницы на лист с обрезкой по ClipPx. Обрезка делается
    /// здесь, а не рендером меньшего размера: иначе обрезанная страница
    /// печаталась бы сжатой, а не подрезанной, — а это разные вещи.
    /// </summary>
    private static void Blit(
        RenderedPageImage image, ComposedPagePx page,
        byte[] sheet, int sheetStride, int sheetWidth, int sheetHeight)
    {
        var clip = page.ClipPx;
        var target = page.TargetPx;

        var left = Math.Max(0, Math.Max(clip.X, target.X));
        var top = Math.Max(0, Math.Max(clip.Y, target.Y));
        var right = Math.Min(sheetWidth, Math.Min(clip.Right, target.Right));
        var bottom = Math.Min(sheetHeight, Math.Min(clip.Bottom, target.Bottom));
        if (right <= left || bottom <= top) return;

        for (var y = top; y < bottom; y++)
        {
            var sourceY = y - target.Y;
            if (sourceY < 0 || sourceY >= image.PixelHeight) continue;

            var sourceX = left - target.X;
            if (sourceX < 0) continue;
            var width = Math.Min(right - left, image.PixelWidth - sourceX);
            if (width <= 0) continue;

            Buffer.BlockCopy(
                image.Bgra, sourceY * image.Stride + sourceX * 4,
                sheet, y * sheetStride + left * 4,
                width * 4);
        }
    }
}
