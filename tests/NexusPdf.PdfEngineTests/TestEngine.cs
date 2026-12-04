global using NexusPdf.Pdf.Abstractions;
using NexusPdf.Pdf.Abstractions.TextBlocks;
using NexusPdf.Pdf.MuPdf.Engine;

namespace NexusPdf.PdfEngineTests;

/// <summary>Движок документов для тестов — тот же, что в программе.</summary>
internal static class TestEngine
{
    public static IPdfRenderEngine Create() => new MuPdfRenderEngine();

    public static IPdfRenderEngine Create(IFontProvider? fonts) => new MuPdfRenderEngine(fonts);

    public static IPdfRenderEngine Create(Func<IFontProvider> fonts) => new MuPdfRenderEngine(fonts);

    /// <summary>Как в программе: со скриптами форм.</summary>
    public static IPdfRenderEngine CreateFull(IFormScriptRuntimeFactory? scripts = null) =>
        new MuPdfRenderEngine { FormScriptFactory = scripts };
}
