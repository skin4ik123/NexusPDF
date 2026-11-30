namespace NexusPdf.Pdf.Abstractions;

/// <summary>
/// Общий контракт «необязательного» движка. Если IsAvailable == false, интерфейс
/// обязан честно сообщать причину, а UI — скрывать/отключать соответствующие функции.
/// Запрещено имитировать работу недоступной функции.
/// </summary>
public interface IEngineFeature
{
    bool IsAvailable { get; }
    string? UnavailableReason { get; }
}

/// <summary>
/// Замена пакета XFA в уже записанном PDF — дописыванием, без перезаписи
/// прежних байтов. Нужна для заполнения гибридных форм (AcroForm + XFA):
/// Adobe Reader показывает значения из пакета datasets, а PDFium менять
/// произвольные объекты документа не умеет. Без этого движка такие формы
/// только показываются и печатаются.
/// </summary>
public interface IXfaPacketWriter
{
    /// <summary>
    /// Пакет <paramref name="packetName"/> получает содержимое
    /// <paramref name="content"/> (нет пакета — добавляется); null — XFA
    /// хранится одним потоком, и заменяется весь XDP.
    /// </summary>
    void Replace(string path, string? password, string? packetName, byte[] content);
}

/// <summary>
/// Приведение сохранённого файла к виду, в котором его примет Acrobat, там,
/// где PDFium записать как надо не умеет.
///
/// Дописывая изменения (подписанный документ, форма с правами Reader), PDFium
/// переписывает заново все объекты, которые успел прочитать, — сотни
/// неизменённых полей, страниц и шрифтов, да ещё и с округлением чисел.
/// Acrobat сверяет каждую ревизию после подписи прав Reader (UR3) с тем, что
/// эти права разрешают, и лишние «изменения» обесценивают подпись: форма
/// перестаёт строить свои поля и сообщает, что документ изменён.
/// </summary>
public interface IPdfRevisionWriter
{
    /// <summary>
    /// <paramref name="savedPath"/> — исходные байты <paramref name="originalPath"/>
    /// и дописанные PDFium ревизии. Файл переписывается как те же исходные
    /// байты плюс ОДНА ревизия, в которой только действительно изменённые и
    /// новые объекты (значения полей, их внешний вид, новые правки).
    /// false — привести не удалось, файл оставлен как был.
    /// </summary>
    bool CompactIncrement(string originalPath, string savedPath, string? password);

    /// <summary>
    /// <paramref name="savedPath"/> записан PDFium заново целиком из
    /// <paramref name="originalPath"/>. Исправляется то, что PDFium при этом
    /// портит или делает недействительным: поток XMP-метаданных он пишет
    /// незашифрованным в зашифрованный файл (читатели получают мусор) — он
    /// берётся из исходного; подпись прав Reader (/Perms /UR3) после
    /// перезаписи заведомо нарушена — она убирается, и Reader открывает форму
    /// как обычную, без сообщения «документ изменён». true — файл исправлен.
    /// </summary>
    bool RepairFullRewrite(string originalPath, string savedPath, string? password);

    /// <summary>
    /// Значения полей (полное имя → значение) — в /V этих полей, дописыванием.
    /// Нужно для полей со скриптом формата: PDFium рисует поле по своему
    /// значению, поэтому в нём — отформатированное («$1,234.50»), а в файле,
    /// как у Acrobat, должно храниться исходное («1234.5»): по нему считают
    /// другие поля. Внешний вид поля остаётся отформатированным.
    /// </summary>
    void WriteFieldValues(string path, string? password, IReadOnlyDictionary<string, string> values);
}

/// <summary>
/// Доступ к структуре документа на уровне объектов PDF в формате JSON qpdf.
/// Нужен там, где у pdfium нет публичного API: слои (/OCProperties) читаются
/// и переключаются только так.
/// </summary>
public interface IPdfStructureJsonEngine : IEngineFeature
{
    /// <summary>Структура документа в JSON qpdf версии 2.</summary>
    Task<string> DescribeJsonAsync(string filePath, string? password, CancellationToken ct);

    /// <summary>Копия документа, в которой перечисленные в патче объекты заменены целиком.</summary>
    Task UpdateFromJsonAsync(
        string sourcePath, string patchJson, string targetPath, string? password, CancellationToken ct);
}

/// <summary>Структурные операции над файлами PDF (линеаризация, оптимизация, проверка). Реализация — qpdf.</summary>
public interface IPdfStructureEngine : IEngineFeature
{
    Task<PdfValidationResult> CheckAsync(string filePath, string? password, CancellationToken ct);
    Task LinearizeAsync(string sourcePath, string targetPath, CancellationToken ct);

    /// <summary>Структурная оптимизация без потери качества: объектные потоки, пересжатие потоков.</summary>
    Task OptimizeAsync(string sourcePath, string targetPath, bool linearize, CancellationToken ct);

    /// <summary>Нормализация в предсказуемый текстовый вид (QDF): нужна для инкрементального подписания.</summary>
    Task NormalizeAsync(string sourcePath, string targetPath, CancellationToken ct);
}

/// <summary>Шифрование/снятие защиты. Реализация — qpdf (AES-256).</summary>
public interface IPdfSecurityEngine : IEngineFeature
{
    Task EncryptAsync(string sourcePath, string targetPath, string userPassword, string? ownerPassword, CancellationToken ct);
    Task DecryptAsync(string sourcePath, string targetPath, string password, CancellationToken ct);
}

/// <summary>Проверка результата сохранения независимым инструментом.</summary>
public interface IPdfValidationEngine : IEngineFeature
{
    Task<PdfValidationResult> ValidateAsync(string filePath, string? password, CancellationToken ct);
}

// Здесь намеренно нет интерфейсов-маркеров для аннотаций, форм, подписей, OCR
// и конвертации. Эти функции реализованы конкретными типами
// (PdfiumDocumentHandle, NexusPdf.Ocr.TesseractOcrEngine, PdfIncrementalSigner,
// ConvertService), а пустой интерфейс «на будущее» создаёт ложное впечатление
// абстракции и, как показал аудит, расходится с реальностью: единственная
// реализация IOcrEngine сообщала «OCR недоступен», когда OCR уже работал.
