using NexusPdf.Pdf.Abstractions;
using NexusPdf.Pdf.Abstractions.TextBlocks;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Основной движок документов на MuPDF: открытие, рендер, текст, формы,
/// сохранение и правка страниц. Все обращения к MuPDF — на одном потоке
/// (<see cref="MuPdfThread"/>).
/// </summary>
public sealed partial class MuPdfRenderEngine : IPdfRenderEngine
{
    private readonly MuPdfThread _thread = MuPdfThread.Shared;

    public MuPdfRenderEngine() : this((IFontProvider?)null) { }

    /// <param name="fonts">
    /// Шрифты текстовых блоков. null — шрифты системы; тесты подставляют свой
    /// каталог, чтобы раскладка не зависела от машины.
    /// </param>
    public MuPdfRenderEngine(IFontProvider? fonts) : this(() => fonts ?? FontCatalog.System) { }

    /// <param name="fonts">
    /// Каталог шрифтов строится только при первой записи текста: сканирование
    /// всех шрифтов системы — чтение сотен файлов.
    /// </param>
    public MuPdfRenderEngine(Func<IFontProvider> fonts)
    {
        Fonts = new Lazy<IFontProvider>(fonts, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Шрифты для добавляемого текста (системные гарнитуры).</summary>
    internal Lazy<IFontProvider> Fonts { get; }

    /// <summary>Исполнитель скриптов форм (песочница). null — скрипты форм не выполняются.</summary>
    public IFormScriptRuntimeFactory? FormScriptFactory { get; init; }

    public string EngineName => "MuPDF";

    public Task<IPdfDocumentHandle> OpenAsync(string filePath, string? password, CancellationToken ct) =>
        OpenCoreAsync(filePath, password, null, ct);

    public Task<IPdfDocumentHandle> OpenWithPreviewAsync(string filePath, string? password, InitialPageRequest request,
        CancellationToken ct) => OpenCoreAsync(filePath, password, request, ct);

    private Task<IPdfDocumentHandle> OpenCoreAsync(string filePath, string? password, InitialPageRequest? preview,
        CancellationToken ct) =>
        _thread.InvokeAsync<IPdfDocumentHandle>(() =>
        {
            var source = MuPdfSource.Open(filePath, password);
            try
            {
                return new MuPdfDocumentHandle(this, _thread, filePath, source, password, preview, ct);
            }
            catch
            {
                source.Dispose();
                throw;
            }
        }, ct);

    public Task<ScanEnhanceStats> EnhanceScansAsync(
        string sourcePath, string? password, string targetPath,
        ScanEnhanceOptions options, IProgress<int>? progress, CancellationToken ct) =>
        _thread.InvokeAsync(() => MuPdfScanEnhancer.Enhance(sourcePath, password, targetPath, options, progress, ct), ct);

    public Task<IReadOnlyList<PageSkew>> MeasureSkewAsync(
        string sourcePath, string? password, IReadOnlyList<int>? pages, CancellationToken ct) =>
        _thread.InvokeAsync(() => MuPdfScanEnhancer.MeasureSkew(sourcePath, password, pages, ct), ct);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
