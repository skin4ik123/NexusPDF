using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

// ВРЕМЕННО: члены, которые ещё переносятся с PDFium. Файл исчезает, когда
// движок закрывает весь интерфейс.
internal sealed partial class MuPdfDocumentHandle
{
    private static NotSupportedException Pending(string what) =>
        new($"MuPDF: «{what}» ещё не перенесено.");


}
