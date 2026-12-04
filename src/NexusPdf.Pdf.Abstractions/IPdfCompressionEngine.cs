namespace NexusPdf.Pdf.Abstractions;

/// <summary>Что и как жать.</summary>
/// <param name="TargetDpi">Целевое разрешение изображений.</param>
/// <param name="Quality">Качество кодирования с потерями (10–95).</param>
/// <param name="StructureOnly">Изображения не трогать вовсе.</param>
/// <param name="SubsetFonts">Урезать встроенные шрифты до используемых глифов.</param>
/// <param name="ScanText">
/// Сканы документов на белой бумаге можно хранить чётким 1-битным текстом
/// (CCITT G4 до 300 DPI) — чисто чёрно-белые целиком, остальные слоями поверх
/// лёгкого фона. Целевое разрешение тогда относится к фото и фону. Выключается
/// в бережном режиме: там скан остаётся картинкой со всеми оттенками.
/// </param>
public readonly record struct PdfCompressionRequest(
    double TargetDpi, int Quality, bool StructureOnly, bool SubsetFonts, bool ScanText = true);

/// <summary>Диапазон разрешений; пустой, если таких изображений нет.</summary>
public readonly record struct DpiRange(int Min, int Max)
{
    public bool IsEmpty => Max <= 0;

    public DpiRange Include(double dpi)
    {
        var value = (int)Math.Round(dpi);
        if (value <= 0) return this;
        return IsEmpty ? new DpiRange(value, value) : new DpiRange(Math.Min(Min, value), Math.Max(Max, value));
    }

    /// <summary>«300» или «200–300».</summary>
    public override string ToString() => IsEmpty ? "" : Max - Min < 5 ? Max.ToString() : $"{Min}–{Max}";
}

/// <summary>
/// Что сделано с изображениями — чтобы честно показать человеку, что
/// получилось: например «текст 300 DPI, фон 100 DPI».
/// </summary>
/// <param name="LayeredScans">Сканов, разложенных на слои (текст, цветные чернила, фон).</param>
/// <param name="BilevelScans">Сканов, ставших 1-битными (CCITT G4).</param>
/// <param name="Pictures">Обычных изображений, пересжатых в JPEG.</param>
/// <param name="TextDpi">Разрешение 1-битного текста.</param>
/// <param name="BackgroundDpi">Разрешение слоя бумаги.</param>
/// <param name="PictureDpi">Разрешение пересжатых изображений.</param>
public sealed record PdfCompressionImageReport(
    int LayeredScans, int BilevelScans, int Pictures,
    DpiRange TextDpi, DpiRange BackgroundDpi, DpiRange PictureDpi)
{
    public static PdfCompressionImageReport Empty { get; } = new(0, 0, 0, default, default, default);

    public bool IsEmpty => LayeredScans == 0 && BilevelScans == 0 && Pictures == 0;
}

/// <param name="BytesBefore">Размер исходника.</param>
/// <param name="BytesAfter">Размер результата.</param>
/// <param name="Recompressed">Сколько изображений пересжато (0 — если движок не считает).</param>
/// <param name="Skipped">Сколько пропущено.</param>
/// <param name="KeptOriginal">Результат оказался не меньше исходника, поэтому оставлен исходник.</param>
/// <param name="Images">Что сделано с изображениями (null — движок не рассказывает).</param>
public readonly record struct PdfCompressionResult(
    long BytesBefore, long BytesAfter, int Recompressed, int Skipped, bool KeptOriginal,
    PdfCompressionImageReport? Images = null);

/// <summary>
/// Сжатие готового файла целиком: изображения, шрифты и структура за один
/// проход. Отдельный интерфейс от <see cref="IPdfRenderEngine"/> потому, что
/// движок сжатия и движок отрисовки — разные библиотеки, и подменять их нужно
/// независимо.
/// </summary>
public interface IPdfCompressionEngine
{
    /// <summary>Доступен ли движок (нативные библиотеки на месте).</summary>
    bool IsAvailable { get; }

    /// <summary>Почему недоступен — для честного сообщения пользователю.</summary>
    string UnavailableReason { get; }

    /// <summary>Сжать <paramref name="sourcePath"/> в <paramref name="targetPath"/>.</summary>
    Task<PdfCompressionResult> CompressAsync(
        string sourcePath, string targetPath, PdfCompressionRequest request, CancellationToken ct);
}
