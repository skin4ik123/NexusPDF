using System.Globalization;
using System.Text;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Pdf.Abstractions.TextBlocks;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Запись текстового блока: обычный текст страницы по общей раскладке плюс
/// метка на каждом объекте, по которой блок потом открывается для правки
/// снова. Формат меток и отпечатка — тот же, что писала версия на PDFium:
/// её файлы открываются блоками, а эти — ею.
/// </summary>
internal sealed partial class MuPdfOverlayWriter
{
    /// <summary>
    /// Точки привязки округляются до сотой пункта, наклон — до тысячной: такие
    /// числа записываются в файл без потерь, и отпечаток блока после
    /// повторного открытия считается по тем же значениям, что при записи.
    /// </summary>
    private const int OriginDecimals = 2;
    private const int OrientationDecimals = 3;

    private void AddTextBlock(TextBlockOverlay block)
    {
        if (!double.IsFinite(block.XPt) || !double.IsFinite(block.YPt) ||
            !double.IsFinite(block.WidthPt) || !double.IsFinite(block.HeightPt) ||
            !double.IsFinite(block.RotationDegrees))
            throw new PdfEngineException("Некорректная рамка текстового блока.");

        var layout = TextBlockLayout.Compute(block, Fonts.Provider);
        var place = new BlockPlacement(block, layout, _pageToUser);
        var written = new List<(string Operations, TextBlockHash.Piece Piece, bool IsText)>();

        foreach (var piece in layout.Lines.SelectMany(l => l.Pieces))
        {
            var font = Fonts.ForFace(piece.Face)
                       ?? throw new PdfEngineException($"Не удалось встроить шрифт «{piece.Family}» в документ.");
            if (piece.Style.LetterSpacingPercent == 0)
            {
                written.Add(BlockGlyphs(font, piece, piece.Text, piece.XPt, place, PieceRef(piece.Paragraph, piece.Start)));
                continue;
            }
            // Межбуквенный интервал — каждая буква (суррогатная пара целиком)
            // своим объектом, как писала прежняя версия: ссылки «абзац:начало»
            // у букв те же, и блок читается одинаково обеими.
            var x = piece.XPt;
            for (var i = 0; i < piece.Text.Length;)
            {
                var length = char.IsHighSurrogate(piece.Text[i]) && i + 1 < piece.Text.Length ? 2 : 1;
                written.Add(BlockGlyphs(font, piece, piece.Text.Substring(i, length), x, place,
                    PieceRef(piece.Paragraph, piece.Start + i)));
                for (var k = 0; k < length; k++)
                    x += piece.AdvancesPt[i + k];
                i += length;
            }
        }

        for (var i = 0; i < layout.Decorations.Count; i++)
        {
            if (BlockDecoration(layout.Decorations[i], place, "d:" + i.ToString(CultureInfo.InvariantCulture)) is { } decoration)
                written.Add(decoration);
        }

        if (written.Count == 0)
            return; // пустой блок в файл не пишется

        var id = (block.BlockId == Guid.Empty ? Guid.NewGuid() : block.BlockId).ToString("N");
        var version = TextBlockCodec.FormatVersion.ToString(CultureInfo.InvariantCulture);
        var hash = TextBlockHash.Compute(written.Select(w => w.Piece));
        var first = written.FindIndex(w => w.IsText);
        for (var i = 0; i < written.Count; i++)
        {
            var (operations, piece, _) = written[i];
            _content.Append('/').Append(MuPdfTextBlockMarks.Tag).Append(" << /Id ").Append(PdfString(id))
                .Append(" /V ").Append(PdfString(version)).Append(" /R ").Append(PdfString(piece.Ref));
            if (i == first)
            {
                _content.Append(" /Data ").Append(PdfString(TextBlockCodec.EncodeStructure(block)))
                    .Append(" /Hash ").Append(PdfString(hash));
            }
            _content.Append(" >> BDC ").Append(operations).Append(" EMC\n");
        }
    }

    /// <summary>Буквы куска блока одним текстовым объектом; отпечаток — по значениям, как они лягут в файл.</summary>
    private (string, TextBlockHash.Piece, bool) BlockGlyphs(
        MuPdfEmbeddedFont font, LaidOutPiece piece, string text, double xPt, BlockPlacement place, string reference)
    {
        var color = piece.Style.ColorArgb;
        // Пространство глифов: начало — точка базовой линии, ось y вверх.
        var m = place.Matrix(xPt, piece.BaselinePt, flipY: true);
        var operations = new StringBuilder()
            .Append("q ").Append(Alpha((int)(color >> 24))).Append(Rgb(color)).Append(" rg BT /")
            .Append(FontResource(font)).Append(' ').Append(Num(piece.FontSizePt)).Append(" Tf ")
            .Append(Matrix(m)).Append(" Tm ")
            .Append(MuPdfEmbeddedFont.Hex(font.Glyphs(text).Select(g => g.Glyph).ToList())).Append(" Tj ET Q")
            .ToString();
        var fingerprint = new TextBlockHash.Piece(reference, font.BaseFont, AsWritten(piece.FontSizePt), color,
            m.A, m.B, m.C, m.D, m.E, m.F);
        return (operations, fingerprint, true);
    }

    /// <summary>Подчёркивание или зачёркивание — закрашенный прямоугольник в своей матрице.</summary>
    private (string, TextBlockHash.Piece, bool)? BlockDecoration(LaidOutDecoration line, BlockPlacement place, string reference)
    {
        if (!(line.WidthPt > 0) || !(line.HeightPt > 0))
            return null;
        var color = line.ColorArgb;
        // Начало прямоугольника — его левый нижний угол, ось y вверх.
        var m = place.Matrix(line.XPt, line.YPt + line.HeightPt, flipY: true);
        var operations = new StringBuilder()
            .Append("q ").Append(Alpha((int)(color >> 24))).Append(Rgb(color)).Append(" rg ")
            .Append(Matrix(m)).Append(" cm 0 0 ").Append(Num(line.WidthPt)).Append(' ').Append(Num(line.HeightPt))
            .Append(" re f Q")
            .ToString();
        return (operations, new TextBlockHash.Piece(reference, "", 0, color, m.A, m.B, m.C, m.D, m.E, m.F), false);
    }

    /// <summary>Число таким, каким его прочтут из файла (запись — пятью знаками после запятой).</summary>
    private static double AsWritten(double value) => double.Parse(Num(value), CultureInfo.InvariantCulture);

    /// <summary>
    /// Строка PDF: печатный ASCII — литералом с экранированием, прочее —
    /// UTF-16BE с меткой порядка байтов.
    /// </summary>
    internal static string PdfString(string value)
    {
        if (value.All(c => c is >= ' ' and <= '~'))
            return "(" + value.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)") + ")";
        return "<FEFF" + Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(value)) + ">";
    }

    /// <summary>
    /// Перевод из координат блока (пункты от левого верхнего угла рамки, ось y
    /// вниз) в координаты PDF: поворот блока по часовой стрелке вокруг центра
    /// рамки, затем рамка страницы (/Rotate, CropBox).
    /// </summary>
    private readonly struct BlockPlacement(TextBlockOverlay block, LaidOutBlock layout, Affine pageToUser)
    {
        private readonly double _cos = Math.Cos(block.RotationDegrees * Math.PI / 180);
        private readonly double _sin = Math.Sin(block.RotationDegrees * Math.PI / 180);

        private (double X, double Y) ToUser(double lx, double ly)
        {
            var (halfW, halfH) = (layout.WidthPt / 2, layout.HeightPt / 2);
            var (dx, dy) = (lx - halfW, ly - halfH);
            return pageToUser.Apply(block.XPt + halfW + dx * _cos - dy * _sin, block.YPt + halfH + dx * _sin + dy * _cos);
        }

        /// <summary>
        /// Матрица объекта, у которого начало координат — в точке (x, y) блока.
        /// flipY: собственная ось y объекта смотрит вверх (так у текста и путей
        /// PDF), а ось блока — вниз.
        /// </summary>
        public Affine Matrix(double x, double y, bool flipY)
        {
            var origin = ToUser(x, y);
            var unitX = ToUser(x + 1, y);
            var unitY = ToUser(x, flipY ? y - 1 : y + 1);
            return new Affine(
                Math.Round(unitX.X - origin.X, OrientationDecimals), Math.Round(unitX.Y - origin.Y, OrientationDecimals),
                Math.Round(unitY.X - origin.X, OrientationDecimals), Math.Round(unitY.Y - origin.Y, OrientationDecimals),
                Math.Round(origin.X, OriginDecimals), Math.Round(origin.Y, OriginDecimals));
        }
    }
}
