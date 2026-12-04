using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Printing;

/// <summary>Страница листа, записанная векторами, и видимая её часть на листе (пункты).</summary>
public sealed record VectorSheetPage(RectPt ClipPt, VectorDrawing Drawing);

/// <summary>
/// Лист для векторной печати: записанные страницы в координатах листа
/// (пункты, ось Y вниз) и его метки. Цветовой режим и метки берутся из плана
/// листа — те же, что у растрового листа и предпросмотра.
/// </summary>
public sealed record VectorSheet(SheetPlan Sheet, IReadOnlyList<VectorSheetPage> Pages);
