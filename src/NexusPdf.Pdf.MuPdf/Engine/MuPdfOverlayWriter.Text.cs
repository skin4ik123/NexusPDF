using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>Надписи и текстовые слои распознавания — обычный текст страницы шрифтом, встроенным в документ.</summary>
internal sealed partial class MuPdfOverlayWriter
{
    /// <summary>
    /// Один текстовый объект: «q [gs] цвет BT /F кегль Tf [3 Tr] матрица Tm
    /// &lt;глифы&gt; Tj ET Q». Матрица переводит пространство текста (кегль 1 =
    /// единица) в координаты PDF.
    /// </summary>
    private void ShowGlyphs(MuPdfEmbeddedFont font, IReadOnlyList<int> glyphs, double size, Affine tm, uint argb, bool invisible = false)
    {
        _content.Append("q ").Append(Alpha((int)(argb >> 24))).Append(Rgb(argb)).Append(" rg BT /")
            .Append(FontResource(font)).Append(' ').Append(Num(size)).Append(" Tf ");
        if (invisible)
            _content.Append("3 Tr ");
        _content.Append(Matrix(tm)).Append(" Tm ").Append(MuPdfEmbeddedFont.Hex(glyphs)).Append(" Tj ET Q\n");
    }

    private void AddText(TextOverlay text)
    {
        if (!double.IsFinite(text.XPt) || !double.IsFinite(text.YPt) ||
            !double.IsFinite(text.FontSizePt) || text.FontSizePt <= 0 || !double.IsFinite(text.RotationDegrees))
            throw new PdfEngineException("Некорректные параметры текстового оверлея.");
        // Гарнитура и начертание — свойства самой надписи; шрифт берётся тот,
        // где есть все её буквы.
        var font = Fonts.ForText(text.FontFamily, text.Bold, text.Italic, text.Text)
                   ?? throw new PdfEngineException(
                       "Для добавления текста нужен системный шрифт TTF (Segoe UI/Arial), но он не найден.");
        if (text.Text.Length == 0)
            return;
        // Точка привязки — верх первой строки; базовая линия ≈ 0,75 кегля ниже.
        var tm = GlyphToUser(text.XPt, text.YPt + text.FontSizePt * 0.75, text.RotationDegrees);
        ShowGlyphs(font, font.Glyphs(text.Text).Select(g => g.Glyph).ToList(), text.FontSizePt, tm, text.ColorArgb);
    }

    /// <summary>
    /// Невидимый текст (Tr 3) поверх скана: глифы не рисуются, но слово
    /// находится поиском, выделяется и копируется.
    /// </summary>
    private void AddOcrLayer(OcrTextLayerOverlay layer, double extraAngleDeg)
    {
        var font = Fonts.Default ?? throw new PdfEngineException(
            "Для текстового слоя OCR нужен системный шрифт TTF (Segoe UI/Arial), но он не найден.");
        foreach (var word in layer.Words)
        {
            if (word.Text.Length == 0 ||
                !double.IsFinite(word.XPt) || !double.IsFinite(word.YPt) ||
                !(word.WidthPt > 0) || !(word.HeightPt > 0))
                continue;
            var size = word.HeightPt;
            var glyphs = font.Glyphs(word.Text).Select(g => g.Glyph).ToList();
            // Рамка распознавания — рамка чернил скана. Чернила глифов
            // растягиваются ровно в неё по обеим осям: иначе слово из
            // заглавных получило бы глифы мельче чернил и выделение съехало бы.
            var local = Affine.Identity;
            if (font.InkBox(glyphs) is { } ink)
            {
                var (bl, bb, br, bt) = (ink.X0 * size, ink.Y0 * size, ink.X1 * size, ink.Y1 * size);
                if (br - bl > 0.01 && bt - bb > 0.01)
                {
                    var sx = Math.Clamp(word.WidthPt / (br - bl), 0.05, 20.0);
                    var sy = Math.Clamp(word.HeightPt / (bt - bb), 0.05, 20.0);
                    local = Affine.Translate(-bl, -bb).Then(Affine.Scale(sx, sy));
                }
            }
            // Начало — левый нижний угол рамки слова.
            var tm = local.Then(GlyphToUser(word.XPt, word.YPt + word.HeightPt, extraAngleDeg));
            ShowGlyphs(font, glyphs, size, tm, 0xFF000000, invisible: true);
        }
    }

    /// <summary>
    /// Редактируемый текст вместо скана: место строки закрывается заплаткой
    /// фона, поверх ставится обычный видимый текст. Без заплатки поверх букв
    /// скана легли бы вторые буквы и строка двоилась бы.
    /// </summary>
    private void AddOcrEditableLayer(OcrEditableTextOverlay layer, double extraAngleDeg)
    {
        foreach (var line in layer.Lines)
        {
            if (line.Text.Length == 0 ||
                !double.IsFinite(line.XPt) || !double.IsFinite(line.YPt) ||
                !(line.WidthPt > 0) || !(line.HeightPt > 0))
                continue;
            // Гарнитура подобрана под начертание оригинала при распознавании.
            var font = Fonts.ForText(line.FontFamily, line.Bold, false, line.Text)
                       ?? throw new PdfEngineException(
                           "Для редактируемого текста нужен системный шрифт TTF (Segoe UI/Arial), но он не найден.");
            var size = line.HeightPt;
            var glyphs = font.Glyphs(line.Text).Select(g => g.Glyph).ToList();
            // Нечего рисовать (одни пробелы) — оригинал не трогается: закрасить
            // строку скана и не поставить ни одной буквы хуже, чем не заменить.
            if (font.InkBox(glyphs) is not { } ink)
                continue;

            // Закрытие оригинала — объектом страницы, а не аннотацией: иначе
            // заплатка легла бы поверх собственного текста. Кусочек настоящего
            // фона лучше ровной заливки: бумага скана неоднородна.
            if (line.Patch is { PixelWidth: > 0, PixelHeight: > 0 } patch &&
                patch.Bgra.Length >= patch.PixelWidth * patch.PixelHeight * 4)
            {
                AddImage(new ImageOverlay(patch.Bgra, patch.PixelWidth, patch.PixelHeight,
                    patch.XPt, patch.YPt, patch.WidthPt, patch.HeightPt), extraAngleDeg);
            }
            else
            {
                var pad = line.PadPt;
                AddFilledRect(line.XPt - pad, line.YPt - pad, line.WidthPt + pad * 2, line.HeightPt + pad * 2,
                    line.BackgroundArgb);
            }

            var (bl, bb, br, bt) = (ink.X0 * size, ink.Y0 * size, ink.X1 * size, ink.Y1 * size);
            var local = Affine.Identity;
            if (br - bl > 0.01 && bt - bb > 0.01)
            {
                // Масштаб — только по ширине и сразу по обеим осям: высота
                // чернил зависит от того, есть ли в строке заглавные и хвосты, и
                // подгонка по ней раздувала низкие строки. Страховка: строка не
                // выходит за свою высоту больше чем на четверть.
                var scale = Math.Clamp(line.WidthPt / (br - bl), 0.05, 20.0);
                var maxScale = line.HeightPt * 1.25 / (bt - bb);
                if (maxScale > 0.0 && scale > maxScale)
                    scale = maxScale;
                local = Affine.Translate(-bl, -bb).Then(Affine.Scale(scale, scale));
            }
            var tm = local.Then(GlyphToUser(line.XPt, line.YPt + line.HeightPt, extraAngleDeg));
            ShowGlyphs(font, glyphs, size, tm, line.InkArgb);
        }
    }
}
