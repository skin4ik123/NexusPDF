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
        _thread.InvokeAsync<IPdfDocumentHandle>(() =>
        {
            var source = MuPdfSource.Open(filePath, password);
            try
            {
                return new MuPdfDocumentHandle(this, _thread, filePath, source, password);
            }
            catch
            {
                source.Dispose();
                throw;
            }
        }, ct);

    internal static NotSupportedException Pending(string what) =>
        new($"MuPDF: «{what}» ещё не перенесено.");

    public Task ComposeAsync(IReadOnlyList<ComposedPage> pages, string targetPath, CancellationToken ct) => throw Pending(nameof(ComposeAsync));
    public Task<IPdfDocumentHandle> CreateBakedPageAsync(IPdfDocumentHandle source, int sourcePageIndex, int extraQuarterTurns, IReadOnlyList<PageOverlay> overlays, CancellationToken ct) => throw Pending(nameof(CreateBakedPageAsync));
    public Task<RenderedPageImage> RenderPageWithOverlaysAsync(IPdfDocumentHandle source, int sourcePageIndex, int extraQuarterTurns, IReadOnlyList<PageOverlay> overlays, int pixelWidth, int pixelHeight, CancellationToken ct) => throw Pending(nameof(RenderPageWithOverlaysAsync));
    public Task<RenderedPageImage> RenderOverlayLayerAsync(IPdfDocumentHandle source, int sourcePageIndex, int extraQuarterTurns, IReadOnlyList<PageOverlay> overlays, int pixelWidth, int pixelHeight, CancellationToken ct) => throw Pending(nameof(RenderOverlayLayerAsync));
    public Task SaveCompositionInPlaceAsync(IPdfDocumentHandle workingCopy, IPdfDocumentHandle baseSource, IReadOnlyList<ComposedPage> composition, string targetPath, InPlaceSaveOptions options, CancellationToken ct) => throw Pending(nameof(SaveCompositionInPlaceAsync));
    public Task CreateImageDocumentAsync(IReadOnlyList<ImagePageSpec> pages, string targetPath, CancellationToken ct) => throw Pending(nameof(CreateImageDocumentAsync));
    public Task<ScanEnhanceStats> EnhanceScansAsync(string sourcePath, string? password, string targetPath, ScanEnhanceOptions options, IProgress<int>? progress, CancellationToken ct) => throw Pending(nameof(EnhanceScansAsync));
    public Task<IReadOnlyList<PageSkew>> MeasureSkewAsync(string sourcePath, string? password, IReadOnlyList<int>? pages, CancellationToken ct) => throw Pending(nameof(MeasureSkewAsync));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
