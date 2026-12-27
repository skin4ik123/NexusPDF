using NexusPdf.Domain;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.UnitTests;

public sealed class SignatureGuideTests
{
    private static RenderedPageImage Blank()
    {
        const int w = 400, h = 500, stride = w * 4 + 8;
        return new(w, h, stride, Enumerable.Repeat((byte)255, stride * h).ToArray());
    }

    private static void Ink(RenderedPageImage page, int left, int top, int width, int height)
    {
        for (int y = top; y < top + height; y++)
        for (int x = left; x < left + width; x++)
            Array.Clear(page.Bgra, y * page.Stride + x * 4, 3);
    }

    private static SignatureGuide Read(RenderedPageImage image) =>
        new(new PdfPageDescriptor(400, 500), image, 25, .3, 0, [], []);

    [Fact]
    public void Different_scans_are_analysed_independently_without_mutating_pixels()
    {
        var first = Blank();
        var next = Blank();
        Ink(first, 30, 270, 135, 2);
        Ink(next, 195, 420, 126, 1);
        var source = first.Bgra.ToArray();
        var a = Assert.Single(Read(first).Suggestions);
        var b = Assert.Single(Read(next).Suggestions);
        Assert.False(a.Overlap);
        Assert.False(b.IsField);
        Assert.Equal(97.5, a.Box.X + a.Box.Width / 2);
        Assert.Equal(258, b.Box.X + b.Box.Width / 2);
        Assert.True(a.Box.Bottom < 270 && b.Box.Bottom < 420 && b.Box.Y > 370);
        Assert.True(first.Bgra.AsSpan().SequenceEqual(source));
    }

    [Fact]
    public void Printed_box_and_interactive_widget_are_distinguished_from_plain_rules()
    {
        var page = Blank();
        Ink(page, 160, 335, 150, 1);
        Ink(page, 160, 390, 150, 1);
        Ink(page, 160, 335, 1, 56);
        Ink(page, 309, 335, 1, 56);
        var guide = Read(page);
        Assert.True(guide.Suggestions[0].IsField);
        Assert.False(guide.OverlapsWidget(guide.Suggestions[0].Box));
        Assert.InRange(guide.Suggestions[0].Box.Y, 335, 390);
        var live = new SignatureGuide(new(400, 500), Blank(), 25, .3, 0, [],
            [new(30, 65, 125, 40, PdfFormFieldKind.Signature, false),
             new(45, 200, 125, 40, PdfFormFieldKind.Signature, true)]);
        var spot = Assert.Single(live.Suggestions);
        Assert.True(spot.IsField && live.OverlapsWidget(spot.Box));
        Assert.True(spot.Box.Y < 100);
    }

    [Fact]
    public void Visually_obstructed_lines_are_reported_and_ranked_after_clear_lines()
    {
        var page = Blank();
        Ink(page, 34, 180, 120, 1);
        Ink(page, 34, 300, 120, 1);
        Ink(page, 80, 284, 11, 6);
        var guide = Read(page);
        Assert.Collection(guide.Suggestions, a => Assert.False(a.Overlap), b => Assert.True(b.Overlap));
        Assert.True(guide.OverlapsInk(guide.At(80, 284)));
        Assert.False(guide.OverlapsInk(guide.At(200, 380)));
    }

    [Theory]
    [InlineData(0, 30, 450)]
    [InlineData(1, 50, 30)]
    [InlineData(2, 370, 50)]
    [InlineData(3, 350, 470)]
    public void Text_overlap_respects_each_rotation(int rotation, double x, double y)
    {
        var guide = new SignatureGuide(new(400, 500), Blank(), 5, .35, rotation,
            [new("abc", new(25,55,35,45), 12, 400, 0xff000000)], []);
        Assert.True(guide.OverlapsInk(guide.At(x, y)));
        Assert.False(guide.OverlapsInk(guide.At(200, 250)));
        Assert.Empty(guide.Suggestions);
    }

    [Fact]
    public void Empty_page_has_no_guessed_position_and_dragging_respects_edges()
    {
        var guide = Read(Blank());
        Assert.Empty(guide.Suggestions);
        var top = guide.At(-30, -80);
        Assert.Equal(0, top.X);
        Assert.Equal(0, top.Y);
        var bottom = guide.At(700, 800);
        Assert.Equal(400, bottom.Right);
        Assert.Equal(500, bottom.Bottom);
        Assert.Equal(.30, bottom.Height / bottom.Width, 5);
    }

    [Fact]
    public void All_confirmed_marks_use_independent_display_frames_and_a_single_undo()
    {
        var doc = DocumentModel.ForNewSource(Guid.NewGuid(), "batch.pdf", 3);
        doc.Pages[0] = doc.Pages[0].Rotated(1);
        doc.Pages[2] = doc.Pages[2].Rotated(3);
        var session = new DocumentSession(doc, null);
        var ink = new ImageOverlay([40,50,70,255], 1, 1, 25, 50, 35, 35) { Layer = ImageLayer.Multiply };
        session.Apply(new RepeatImageOperation([(0, ink, 0), (2, ink with { XPt = 270, YPt = 320 }, 0)]));
        Assert.True(session.IsDirty);
        Assert.Empty(doc.Pages[1].OverlayList);
        foreach (int i in new[] { 0, 2 })
        {
            var page = doc.Pages[i];
            var saved = Assert.IsType<ImageOverlay>(Assert.Single(page.OverlayList));
            Assert.Equal(page.RotationOffset, saved.PlacedRotation);
            var (display, _) = OverlayDisplayMapper.ToFrame(saved, page.RotationOffset, 500, 400);
            var placed = Assert.IsType<ImageOverlay>(display);
            Assert.Equal(i == 0 ? 25 : 270, placed.XPt);
            Assert.Equal(i == 0 ? 50 : 320, placed.YPt);
            Assert.Same(ink.Bgra, placed.Bgra);
        }
        session.Undo();
        Assert.False(session.IsDirty);
        Assert.All(doc.Pages, p => Assert.Empty(p.OverlayList));
    }

    [Fact]
    public void Cancellation_and_invalid_preview_buffers_are_rejected()
    {
        Assert.Throws<OperationCanceledException>(() =>
            new SignatureGuide(new(400,500), Blank(), 25, .25, 0, [], [], new CancellationToken(true)));
        Assert.Throws<ArgumentException>(() => Read(new(400,500,1600,[0])));
    }
}
