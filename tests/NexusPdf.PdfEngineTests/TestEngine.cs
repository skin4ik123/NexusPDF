global using NexusPdf.Pdf.Abstractions;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Pdf.Abstractions.TextBlocks;
using NexusPdf.Pdf.MuPdf;
using NexusPdf.Pdf.MuPdf.Engine;
using NexusPdf.Pdf.Pdfium;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Движок документов для тестов. На время переноса на MuPDF набор тестов
/// гоняется на обоих движках: NEXUS_ENGINE=pdfium — прежний, иначе MuPDF.
/// </summary>
internal static class TestEngine
{
    public static bool IsPdfium =>
        string.Equals(Environment.GetEnvironmentVariable("NEXUS_ENGINE"), "pdfium", StringComparison.OrdinalIgnoreCase);

    public static IPdfRenderEngine Create() => IsPdfium ? new PdfiumRenderEngine() : new MuPdfRenderEngine();

    public static IPdfRenderEngine Create(IFontProvider? fonts) =>
        IsPdfium ? new PdfiumRenderEngine(null, fonts) : new MuPdfRenderEngine(fonts);

    public static IPdfRenderEngine Create(Func<IFontProvider> fonts) =>
        IsPdfium ? new PdfiumRenderEngine(null, fonts) : new MuPdfRenderEngine(fonts);

    /// <summary>Как в программе: с записью XFA-данных и ревизий.</summary>
    public static IPdfRenderEngine CreateFull(IFormScriptRuntimeFactory? scripts = null) =>
        IsPdfium
            ? new PdfiumRenderEngine(new MuPdfXfaPacketWriter())
            {
                RevisionWriter = new MuPdfRevisionWriter(),
                FormScriptSource = new MuPdfFormScriptSource(),
                FormScriptFactory = scripts,
            }
            : new MuPdfRenderEngine { FormScriptFactory = scripts };
}
