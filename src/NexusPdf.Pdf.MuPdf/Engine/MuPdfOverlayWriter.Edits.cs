using System.Globalization;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Pdf.Abstractions.TextBlocks;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Правки существующего содержимого: замена страницы растром, снятие
/// заменяемых абзацев и блоков, правка строки и картинки на месте. Поток
/// правится по байтам (<see cref="MuPdfContentEditor"/>): прочие объекты
/// страницы — их цвета, градиенты, обтравки, метки — остаются как были.
/// </summary>
internal sealed partial class MuPdfOverlayWriter
{
    private const string LineInReplacedParagraph =
        "Строка правится отдельно, но она же входит в абзац, который заменяется блоком: " +
        "такие правки противоречат друг другу. Отмените одну из них и сохраните снова.";

    private const string ParagraphChanged =
        "Текст страницы изменился после того, как абзац открыли для правки, — заменять его нельзя: " +
        "запись сняла бы чужие объекты. Откройте документ заново и повторите правку.";

    private const string LineNotFound = "Текст для замены не найден: содержимое страницы изменилось.";

    /// <summary>
    /// Замена страницы растром — ПЕРВОЙ: содержимое и его ресурсы уходят, на
    /// всю рамку в её ориентации встаёт картинка, остальные правки ложатся
    /// поверх. Аннотации, ссылки и поля живут в /Annots и не трогаются.
    /// </summary>
    private bool ApplyRasterReplacement(IReadOnlyList<PageOverlay> overlays)
    {
        if (overlays.OfType<PageRasterReplacement>().LastOrDefault() is not { } replacement)
            return false;
        mupdf.mupdf.pdf_dict_puts(_page, "Resources", mupdf.mupdf.pdf_new_dict(_doc, 4));
        MuPdfContent.Replace(_doc, _page, []);
        _fontNames.Clear();
        _alphaStates.Clear();
        AddImage(new ImageOverlay(replacement.Bgra, replacement.PixelWidth, replacement.PixelHeight,
            0, 0, _width, _height), 0);
        return true;
    }

    /// <summary>
    /// Снятие объектов заменяемых абзацев и блоков, правка строк и картинок
    /// на месте. Объекты адресуются номерами, какими их видел пользователь:
    /// поток не перестраивается, поэтому номера не сдвигаются от соседних правок.
    /// </summary>
    private void ApplyContentEdits(IReadOnlyList<PageOverlay> overlays, bool rasterReplaced)
    {
        var paragraphs = overlays.OfType<TextParagraphReplacement>().ToList();
        var blocks = overlays.OfType<TextBlockReplacement>().ToList();
        var lines = overlays.OfType<TextObjectReplacement>().ToList();
        var images = overlays.OfType<ImageObjectReplacement>().ToList();
        if (paragraphs.Count + blocks.Count + lines.Count + images.Count == 0)
            return;
        if (rasterReplaced)
        {
            // На странице уже только растр: снимать нечего, а строку или
            // картинку, которые правились отдельно, больше не найти.
            if (lines.Count > 0)
                throw new PdfEngineException(LineNotFound);
            if (images.Count > 0)
                throw new PdfEngineException("Изображение для замены не найдено: содержимое страницы изменилось.");
            return;
        }

        using var model = MuPdfContentModel.Read(_doc, _page, descendForms: false, CancellationToken.None);
        var editor = new MuPdfContentEditor(model);
        var removals = new HashSet<ContentObject>(ReferenceEqualityComparer.Instance);
        if (paragraphs.Count > 0)
            removals.UnionWith(ParagraphObjects(model, paragraphs));
        foreach (var block in blocks)
            removals.UnionWith(TextBlockObjects(model, block.BlockId));

        // Две правки одной строки (картинки) — действует последняя, как раньше.
        var unmarked = new HashSet<ContentMarkedSequence>(ReferenceEqualityComparer.Instance);
        foreach (var line in lines.GroupBy(l => string.Join(',', l.ObjectPath)).Select(g => g.Last()))
        {
            ReplaceTextObject(model, editor, line, removals);
            ForgetActualText(model, editor, line.ObjectPath, unmarked);
        }
        foreach (var image in images.GroupBy(i => i.ObjectIndex).Select(g => g.Last()))
            ReplaceImageObject(model, editor, image, removals);
        // Снятой строке метка не мешает: без глифов внутри её текст не читает
        // ни MuPDF, ни poppler.
        foreach (var obj in removals)
            editor.Remove(obj);
        if (editor.Changed)
            MuPdfContent.Replace(_doc, _page, editor.Build());
    }

    private static ContentObject? TopLevelObject(MuPdfContentModel model, int index) =>
        index >= 0 && index < model.Objects.Count && model.Objects[index].Path[0] == index ? model.Objects[index] : null;

    /// <summary>
    /// Объекты заменяемых абзацев. Проверяются ВСЕ: каждый путь обязан вести к
    /// объекту с тем же отпечатком (текст, место, кегль или рамка линии), иначе
    /// — отказ записи с объяснением, а не тихая порча страницы. Только объекты
    /// верхнего уровня: формы общие для страниц.
    /// </summary>
    private static List<ContentObject> ParagraphObjects(MuPdfContentModel model, IReadOnlyList<TextParagraphReplacement> paragraphs)
    {
        var found = new List<ContentObject>();
        foreach (var reference in paragraphs.SelectMany(p => p.Objects))
        {
            var obj = reference.Path.Count == 1 ? TopLevelObject(model, reference.Path[0]) : null;
            var actual = obj?.Kind switch
            {
                ContentObjectKind.Text => MuPdfDocumentHandle.TextFingerprint(obj),
                ContentObjectKind.Path => MuPdfDocumentHandle.PathFingerprint(obj),
                _ => null,
            };
            if (obj == null || actual == null || !string.Equals(actual, reference.Fingerprint, StringComparison.Ordinal))
                throw new PdfEngineException(ParagraphChanged);
            found.Add(obj);
        }
        return found;
    }

    /// <summary>Все объекты блока на странице (верхнего уровня — только так блок и пишется).</summary>
    private static List<ContentObject> TextBlockObjects(MuPdfContentModel model, Guid blockId)
    {
        var id = blockId.ToString("N");
        var reader = new MuPdfTextBlockMarks(model.Data);
        var found = model.Objects.Where(obj => !reader.Exhausted && reader.Read(obj)?.Id == id).ToList();
        // Метки дочитать не удалось — часть старых объектов могла остаться, и
        // новая версия легла бы поверх них. Лучше отказать, чем задвоить текст.
        if (reader.Exhausted || model.Truncated)
            throw new PdfEngineException("Страница перегружена метками блоков: заменить блок на ней нельзя.");
        return found;
    }

    // ----- Метка «настоящий текст» -----

    /// <summary>
    /// Строку правят, а метка вокруг неё говорит «настоящий текст
    /// здесь такой-то» (/ActualText: так пишут лигатуры и знаки, которые
    /// глифами не выразить). Программы читают такой текст по метке, а не по
    /// глифам, и после правки поиск и копирование находили бы прежние слова.
    /// С метки снимается только это свойство: номер в структуре документа,
    /// язык и прочее остаются.
    /// </summary>
    private void ForgetActualText(MuPdfContentModel model, MuPdfContentEditor editor, IReadOnlyList<int> path,
        HashSet<ContentMarkedSequence> done)
    {
        if (path.Count != 1 || TopLevelObject(model, path[0]) is not { Kind: ContentObjectKind.Text } obj)
            return;
        foreach (var sequence in obj.Marks)
        {
            if (done.Add(sequence) && WithoutActualText(editor.Model.Data, sequence) is { } header)
                editor.Replace(sequence.Start, sequence.HeaderEnd, header);
        }
    }

    /// <summary>Заголовок метки (… BDC) без /ActualText; null — этого свойства у метки нет.</summary>
    private string? WithoutActualText(byte[] data, ContentMarkedSequence sequence)
    {
        if (sequence.InlineProperties is { } tokens)
        {
            // Свойства в самом потоке: из записи вырезаются ключ и его значение.
            var depth = 0;
            var isKey = true;
            for (var i = 0; i < tokens.Count; i++)
            {
                var token = tokens[i];
                if (token.Kind is ContentTokenKind.DictStart or ContentTokenKind.ArrayStart)
                {
                    depth++;
                    continue;
                }
                if (token.Kind is ContentTokenKind.DictEnd or ContentTokenKind.ArrayEnd)
                {
                    depth--;
                    if (depth == 1)
                        isKey = !isKey; // закрылось значение-массив или словарь
                    if (depth == 0)
                        break;
                    continue;
                }
                if (depth != 1)
                    continue;
                if (isKey && token.Kind == ContentTokenKind.Name && i + 1 < tokens.Count &&
                    tokens[i + 1].Kind is ContentTokenKind.String or ContentTokenKind.HexString &&
                    PdfContentValues.Name(data, token) == "ActualText")
                {
                    return Latin1(data, sequence.Start, token.Start) + Latin1(data, tokens[i + 1].End, sequence.HeaderEnd);
                }
                isKey = !isKey;
            }
            return null;
        }
        if (sequence.NamedProperties is not { } named ||
            MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_gets(named, "ActualText")))
            return null;
        // Свойства в ресурсах страницы: их могут делить с другими метками, так
        // что меняется не словарь, а ссылка этой метки — на копию без свойства.
        var copy = mupdf.mupdf.pdf_copy_dict(named);
        mupdf.mupdf.pdf_dict_dels(copy, "ActualText");
        var name = MuPdfContent.AddResource(_doc, _page, "Properties", "NxMc", copy);
        var header = PdfContentLexer.Operations(data[sequence.Start..sequence.HeaderEnd]).First();
        var tag = header.Operands[0];
        return Latin1(data, sequence.Start + tag.Start, sequence.Start + tag.End) + " /" + name + " BDC";

        static string Latin1(byte[] bytes, int start, int end) =>
            System.Text.Encoding.Latin1.GetString(bytes, start, end - start);
    }

    // ----- Строка на месте -----

    private void ReplaceTextObject(MuPdfContentModel model, MuPdfContentEditor editor, TextObjectReplacement replacement,
        HashSet<ContentObject> removals)
    {
        // Объект внутри формы найти можно, а сохранить правку на месте —
        // нельзя: форма общая для страниц. Падаем вслух, а не теряем правку.
        if (replacement.ObjectPath.Count > 1)
            throw new PdfEngineException(
                "Эта строка лежит внутри вложенного объекта документа, и сохранить её правку нельзя.");
        var obj = replacement.ObjectPath.Count == 1 ? TopLevelObject(model, replacement.ObjectPath[0]) : null;
        if (obj == null)
            throw new PdfEngineException(LineNotFound);
        if (obj.Kind != ContentObjectKind.Text || obj.Text is not { } text)
            throw new PdfEngineException("Объект по указанному адресу больше не является текстом.");
        if (removals.Contains(obj))
            throw new PdfEngineException(LineInReplacedParagraph);

        // Шрифт документа остаётся, пока не сменили гарнитуру или начертание
        // и в нём есть все буквы: строка выглядит как исходная и с новым
        // кеглем или цветом.
        var bold = replacement.Bold ?? text.Font?.Bold ?? false;
        var italic = replacement.Italic ?? text.Font?.Italic ?? false;
        var sameFamily = string.IsNullOrWhiteSpace(replacement.FontFamily);
        var keepFont = sameFamily && text.Font is { } own && bold == own.Bold && italic == own.Italic;
        if (keepFont && MuPdfTextReshow.Build(obj, replacement.Text) is { } plan)
        {
            var restyles = replacement.FontSizePt > 0 || replacement.ColorArgb != 0;
            editor.Replace(obj.Start, obj.End, restyles && RestyleInFont(model, obj, replacement, plan) is { } restyled
                ? restyled
                : Reshow(model, obj, plan));
            return;
        }
        // Новый шрифт: сменили гарнитуру или начертание либо в шрифте документа
        // нет нужных букв (урезанный шрифт). Без смены гарнитуры берётся
        // гарнитура исходной строки — правка выглядит как можно ближе к ней.
        var family = sameFamily ? FamilyOf(text.Font?.BaseFont ?? "") : replacement.FontFamily;
        editor.Replace(obj.Start, obj.End, Restyle(model, obj, replacement, family, bold, italic));
    }

    /// <summary>
    /// Тот же шрифт, новый текст: нетронутые начало и конец строки — как в
    /// исходном показе, со всеми сдвигами. Сдвиг после строки остаётся прежним
    /// (число в TJ досчитывает разницу ширин): текст за ней в той же строке не
    /// съезжает.
    /// </summary>
    private static string Reshow(MuPdfContentModel model, ContentObject obj, MuPdfTextReshow.Plan plan)
    {
        var text = obj.Text!;
        var vertical = text.Font!.WMode == 1;
        var shift = (vertical ? text.Displacement.Ty : text.Displacement.Tx) - plan.Advance;
        var scale = vertical ? text.Size : text.Size * text.Th;
        var tail = Math.Abs(scale) < 1e-9 || Math.Abs(shift) < 1e-6 ? 0 : -shift * 1000 / scale;
        return LinePrefix(model, obj, moveLine: true) + plan.Show(tail);
    }

    /// <summary>
    /// Строка тем же шрифтом документа, но другим кеглем или цветом. Пишется
    /// своим q…Q: кегль и цвет после неё возвращаются сами, а интервалы,
    /// сжатие, подъём и режим показа строка наследует от исходной. null —
    /// шрифт объекта задан не оператором Tf (имени ресурса нет), а кегль
    /// меняют: тогда строка пишется как обычный показ.
    /// </summary>
    private string? RestyleInFont(MuPdfContentModel model, ContentObject obj, TextObjectReplacement replacement,
        MuPdfTextReshow.Plan plan)
    {
        var text = obj.Text!;
        var resize = replacement.FontSizePt > 0;
        if (resize && text.FontResource.Length == 0)
            return null;
        var ops = new System.Text.StringBuilder();
        ops.Append(LinePrefix(model, obj, moveLine: false)).Append("ET q ").Append(Colour(obj, replacement.ColorArgb)).Append("BT ");
        if (resize)
        {
            ops.Append(PdfContentValues.NameToken(text.FontResource)).Append(' ')
                .Append(Num(RawSize(obj, replacement.FontSizePt))).Append(" Tf ");
        }
        ops.Append(Matrix(text.TmStart)).Append(" Tm ").Append(plan.Show()).Append(' ');
        return ops.Append(Reopen(obj)).ToString();
    }

    /// <summary>
    /// Строка новым шрифтом — на том же месте в порядке рисования: текстовый
    /// объект закрывается, строка пишется своим q…Q с матрицей исходной, затем
    /// объект открывается снова с прежней матрицей строки и точкой после
    /// исходного текста. Режим показа остаётся исходным: скрытый слой
    /// распознавания не проступает поверх скана, контурный текст — контурный.
    /// </summary>
    private string Restyle(MuPdfContentModel model, ContentObject obj, TextObjectReplacement replacement,
        string family, bool bold, bool italic)
    {
        var text = obj.Text!;
        var size = replacement.FontSizePt > 0 ? RawSize(obj, replacement.FontSizePt) : text.Size;
        if (Math.Abs(size) < 1e-9)
            size = 12; // у объекта без кегля хоть что-то читаемое
        var font = Fonts.ForText(family, bold, italic, replacement.Text)
                   ?? throw new PdfEngineException("Для смены шрифта нужен системный TTF (Segoe UI/Arial), но он не найден.");

        // Матрица исходной строки (с CTM) — переводится в текущее пространство.
        var (full, x, y, _) = MuPdfDocumentHandle.TextGeometry(obj);
        var target = new Affine(full.A, full.B, full.C, full.D, x, y);
        var ctm = obj.Ctm;
        var local = Math.Abs(ctm.A * ctm.D - ctm.B * ctm.C) > 1e-12 ? target.Then(ctm.Invert()) : target;

        var ops = new System.Text.StringBuilder();
        ops.Append(LinePrefix(model, obj, moveLine: false))
            .Append("ET q ").Append(Colour(obj, replacement.ColorArgb)).Append("BT /")
            .Append(FontResource(font)).Append(' ').Append(Num(size))
            .Append(" Tf 0 Tc 0 Tw 100 Tz 0 Ts ").Append(Matrix(local)).Append(" Tm ");
        if (replacement.Text.Length > 0)
            ops.Append(MuPdfEmbeddedFont.Hex(font.Glyphs(replacement.Text).Select(g => g.Glyph).ToList())).Append(" Tj ");
        return ops.Append(Reopen(obj)).ToString();
    }

    /// <summary>
    /// Число для Tf, при котором строка видна кеглем <paramref name="visible"/>:
    /// матрицы строки остаются прежними, поэтому кегль делится на их масштаб
    /// (у многих программ в Tf стоит 1, а размер задан матрицей). Знак — как у
    /// исходного: отрицательный кегль в паре с перевёрнутой матрицей — обычная строка.
    /// </summary>
    private static double RawSize(ContentObject obj, double visible)
    {
        var scale = MuPdfDocumentHandle.EmScale(MuPdfDocumentHandle.TextGeometry(obj).Full);
        var raw = scale > 1e-9 ? visible / scale : visible;
        return obj.Text!.Size < 0 ? -raw : raw;
    }

    /// <summary>
    /// Операторы нового цвета строки; пусто — цвет не меняли, и строка
    /// рисуется цветом исходной, в каком бы пространстве он ни был задан.
    /// Обводка красится вместе с заливкой там, где она и есть буквы: у
    /// контурного текста и у «жирного» обводкой того же цвета.
    /// </summary>
    private string Colour(ContentObject obj, uint argb)
    {
        if (argb == 0)
            return "";
        var alpha = (int)(argb >> 24);
        var mode = obj.Text!.RenderMode;
        var outline = mode is 1 or 5 || (mode is 2 or 6 && obj.StrokeArgb == obj.FillArgb);
        return outline
            ? Alpha(alpha, alpha) + Rgb(argb) + " rg " + Rgb(argb) + " RG "
            : Alpha(alpha) + Rgb(argb) + " rg ";
    }

    /// <summary>
    /// Конец строки, написанной своим q…Q: текстовый объект открывается снова
    /// с прежней матрицей строки, и точка текста встаёт туда, где она была
    /// после исходной строки, — текст за ней не съезжает.
    /// </summary>
    private static string Reopen(ContentObject obj)
    {
        var text = obj.Text!;
        var ops = new System.Text.StringBuilder("ET Q BT ").Append(Matrix(text.Tlm)).Append(" Tm");

        // Точка после исходной строки — сдвигом от начала строки вдоль письма.
        var vertical = text.Font?.WMode == 1;
        var linear = new Affine(text.Tlm.A, text.Tlm.B, text.Tlm.C, text.Tlm.D, 0, 0);
        var (lx, ly) = text.Tlm.Apply(0, 0);
        var (ex, ey) = text.TmEnd.Apply(0, 0);
        var det = linear.A * linear.D - linear.B * linear.C;
        var (dx, dy) = Math.Abs(det) > 1e-12 ? linear.Invert().Apply(ex - lx, ey - ly) : (0, 0);
        var shift = vertical ? dy : dx;
        var scale = vertical ? text.Size : text.Size * text.Th;
        if (Math.Abs(shift) > 1e-6)
        {
            if (Math.Abs(scale) > 1e-9)
                ops.Append(" [").Append(Num(-shift * 1000 / scale)).Append("] TJ");
            else
                ops.Append(' ').Append(Matrix(text.TmEnd)).Append(" Tm");
        }
        return ops.ToString();
    }

    /// <summary>Действие ' и " до показа: перевод строки и (у ") интервалы — они переживают замену.</summary>
    private static string LinePrefix(MuPdfContentModel model, ContentObject obj, bool moveLine)
    {
        if (obj.Operator is not ("'" or "\""))
            return "";
        var prefix = "";
        if (obj.Operator == "\"")
        {
            var operation = PdfContentLexer.Operations(model.Data[obj.Start..obj.End]).First();
            string Operand(int i) => i < operation.Operands.Length
                ? System.Text.Encoding.Latin1.GetString(model.Data, obj.Start + operation.Operands[i].Start, operation.Operands[i].Length)
                : "0";
            prefix = Operand(0) + " Tw " + Operand(1) + " Tc ";
        }
        return moveLine ? prefix + "T* " : prefix;
    }

    /// <summary>Гарнитура по имени шрифта PDF: без метки подмножества, начертания и суффиксов PostScript.</summary>
    internal static string FamilyOf(string baseFont) => PdfFontCatalog.FamilyOfDocumentFont(baseFont);

    // ----- Картинка на месте -----

    /// <summary>
    /// Новый растр у СУЩЕСТВУЮЩЕГО места изображения: меняется только ссылка
    /// на картинку, матрица размещения, обтравка, прозрачность и порядок
    /// рисования остаются. Прежний объект картинки не трогается — его могут
    /// рисовать и другие страницы.
    /// </summary>
    private void ReplaceImageObject(MuPdfContentModel model, MuPdfContentEditor editor, ImageObjectReplacement replacement,
        HashSet<ContentObject> removals)
    {
        var obj = TopLevelObject(model, replacement.ObjectIndex)
                  ?? throw new PdfEngineException("Изображение для замены не найдено: содержимое страницы изменилось.");
        if (obj.Kind != ContentObjectKind.Image)
            throw new PdfEngineException("Объект по указанному номеру больше не является изображением.");
        if (removals.Contains(obj))
            throw new PdfEngineException(LineInReplacedParagraph);
        var xobject = MuPdfImageWriter.Add(_doc, replacement.Bgra, replacement.PixelWidth, replacement.PixelHeight, null);
        var name = MuPdfContent.AddResource(_doc, _page, "XObject", "NxIm", xobject);
        editor.Replace(obj.Start, obj.End, "/" + name + " Do");
    }

    private static string PieceRef(int paragraph, int start) =>
        paragraph.ToString(CultureInfo.InvariantCulture) + ":" + start.ToString(CultureInfo.InvariantCulture);
}
