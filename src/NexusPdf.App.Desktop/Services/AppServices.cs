using NexusPdf.Application;
using NexusPdf.Infrastructure;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Pdf.MuPdf;
using NexusPdf.Pdf.Qpdf;

namespace NexusPdf.App.Desktop.Services;

/// <summary>Общие для всех окон сервисы приложения.</summary>
public sealed class AppServices : IAsyncDisposable
{
    public AppServices(IPdfRenderEngine engine, AppSettings settings, JsonSettingsStore store)
    {
        Engine = engine;
        Settings = settings;
        SettingsStore = store;
        // Слой печати сам языков не знает: проверку перед печатью, ошибки
        // диапазона и шаги ручного дуплекса он отдаёт ключами словаря.
        NexusPdf.Printing.PrintText.Resolver = (key, args) =>
            args.Length == 0
                ? NexusPdf.App.Desktop.Localization.Loc.Get(key)
                : NexusPdf.App.Desktop.Localization.Loc.F(key, args);
        Cache = new RenderCache(settings.RenderCacheMegabytes);
        SaveService = new SaveService(engine);
        Qpdf = new QpdfEngine();
        Compression = new MuPdfCompressionEngine();
        Tools = new DocumentToolsService(engine, Qpdf, Qpdf, Compression);
        Signatures = new SignatureStore();
        OcrEngine = new NexusPdf.Ocr.RetainedTextRecognizer(CreateRecognizer(settings));
        Ocr = new OcrService(OcrEngine);
        Convert = new ConvertService(engine, Ocr);
    }

    /// <summary>
    /// Движок распознавания по настройкам. PaddleOCR точнее и стоит по
    /// умолчанию, но если его модели не загружены — честно берётся Tesseract,
    /// а не выключается вся функция.
    /// </summary>
    private static NexusPdf.Ocr.ITextRecognizer CreateRecognizer(AppSettings settings)
    {
        if (!string.Equals(settings.OcrEngine, "tesseract", StringComparison.OrdinalIgnoreCase))
        {
            var paddle = new NexusPdf.Ocr.Paddle.PaddleOcrEngine(
                AppContext.BaseDirectory, settings.OcrLanguagePack);
            if (paddle.IsAvailable)
                return paddle;
            Serilog.Log.Information(
                "PaddleOCR недоступен ({Reason}), распознавание идёт на Tesseract",
                paddle.UnavailableReason);
            paddle.Dispose();
        }
        return new NexusPdf.Ocr.TesseractOcrEngine();
    }

    public IPdfRenderEngine Engine { get; }
    public AppSettings Settings { get; }
    public JsonSettingsStore SettingsStore { get; }
    public RenderCache Cache { get; }
    public SaveService SaveService { get; }
    public QpdfEngine Qpdf { get; }

    /// <summary>Движок сжатия (MuPDF): изображения, шрифты и структура за один проход.</summary>
    public IPdfCompressionEngine Compression { get; }
    public DocumentToolsService Tools { get; }
    /// <summary>Отправка заданий центра печати в очередь Windows.</summary>
    private readonly Lazy<NexusPdf.App.Desktop.Services.Printing.PrintJobService> _printJobs = new(() => new());
    public NexusPdf.App.Desktop.Services.Printing.PrintJobService PrintJobs => _printJobs.Value;

    /// <summary>Наблюдение за отправленными заданиями: ход, пауза, отмена.</summary>
    private readonly Lazy<NexusPdf.App.Desktop.Services.Printing.PrintQueueService> _printQueue = new(() => new());
    public NexusPdf.App.Desktop.Services.Printing.PrintQueueService PrintQueue => _printQueue.Value;

    /// <summary>Документы Office → PDF экспортом самого Office (ссылки и оглавление живут).</summary>
    private readonly Lazy<NexusPdf.Office.OfficeToPdfConverter> _office = new(() => new());
    public NexusPdf.Office.OfficeToPdfConverter Office => _office.Value;
    public SignatureStore Signatures { get; }
    public NexusPdf.Ocr.ITextRecognizer OcrEngine { get; private set; }
    public OcrService Ocr { get; private set; }

    /// <summary>
    /// Смена движка или языкового пакета из интерфейса. Движок один на всё
    /// приложение: иначе распознавание из окна Paint осталось бы на старом
    /// языке, а модели (59 МБ детектор) грузились бы дважды.
    /// </summary>
    public void ApplyOcrSettings(string engineId, string languagePack)
    {
        if (string.Equals(Settings.OcrEngine, engineId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Settings.OcrLanguagePack, languagePack, StringComparison.OrdinalIgnoreCase) &&
            OcrEngine.IsAvailable)
            return;

        Settings.OcrEngine = engineId;
        Settings.OcrLanguagePack = languagePack;
        SaveSettings();

        var previous = OcrEngine;
        OcrEngine = new NexusPdf.Ocr.RetainedTextRecognizer(CreateRecognizer(Settings));
        Ocr = new OcrService(OcrEngine);
        Convert = new ConvertService(Engine, Ocr);
        previous.Dispose();
    }
    public ConvertService Convert { get; private set; }

    public void SaveSettings()
    {
        try
        {
            SettingsStore.Save(Settings);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Не удалось сохранить настройки");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_printQueue.IsValueCreated) _printQueue.Value.Dispose();
        OcrEngine.Dispose();
        await Engine.DisposeAsync();
    }
}
