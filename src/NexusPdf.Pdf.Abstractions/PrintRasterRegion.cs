namespace NexusPdf.Pdf.Abstractions;

/// <summary>
/// Прямоугольник исходного растра в пикселях после поворота и его место
/// на готовом листе. Масштаб задаётся полной страницей, не фрагментом.
/// </summary>
public sealed record PrintRasterRegion(
    int SourceX, int SourceY, int Width, int Height,
    RenderedPageImage Sheet, int Left, int Top)
{
    public void Validate(int pageWidth, int pageHeight)
    {
        if (Width < 1 || Height < 1 || SourceX < 0 || SourceY < 0 ||
            (long)SourceX + Width > pageWidth || (long)SourceY + Height > pageHeight ||
            Left < 0 || Top < 0 || (long)Left + Width > Sheet.PixelWidth ||
            (long)Top + Height > Sheet.PixelHeight || Sheet.Stride < (long)Sheet.PixelWidth * 4 ||
            (long)Sheet.Stride * Sheet.PixelHeight > Sheet.Bgra.Length)
            throw new ArgumentException("Область печати выходит за границу растра.");
    }
}

/// <summary>Движок умеет отрисовать только видимую часть страницы прямо на лист.</summary>
public interface IPrintRegionRenderer
{
    Task RenderPrintRegionAsync(int pageIndex, int pageWidth, int pageHeight, int extraQuarterTurns,
        PrintContentOptions options, PrintRasterRegion region, CancellationToken ct);
}

/// <summary>Use screen rules for layers, annotations, form fields and hairlines.</summary>
public interface IScreenRegionRenderer
{
    Task RenderScreenRegionAsync(int pageIndex, int pageWidth, int pageHeight, int extraQuarterTurns,
        PrintRasterRegion region, CancellationToken ct);
}
