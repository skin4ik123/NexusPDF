using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using NexusPdf.Ux;

namespace NexusPdf.App.Desktop.Views;

/// <summary>Realize only visible rows and one spare row on either side. Item
/// containers keep their identity while visible, including during drag/drop.</summary>
public sealed class PageGridPanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty CardWidthProperty = DependencyProperty.Register(
        nameof(CardWidth), typeof(double), typeof(PageGridPanel),
        new FrameworkPropertyMetadata(150d, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty CardHeightProperty = DependencyProperty.Register(
        nameof(CardHeight), typeof(double), typeof(PageGridPanel),
        new FrameworkPropertyMetadata(220d, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public double CardWidth { get => (double)GetValue(CardWidthProperty); set => SetValue(CardWidthProperty, value); }
    public double CardHeight { get => (double)GetValue(CardHeightProperty); set => SetValue(CardHeightProperty, value); }
    private double CellWidth => CardWidth + 24;
    private double CellHeight => CardHeight + 48;
    private CardViewport _grid = new(1, 0, 0, 0, 0);
    private double _offset;
    private int _pendingIndex = -1;
    private Size _viewport;

    protected override Size MeasureOverride(Size size)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        if (owner == null) return default;
        if (!double.IsFinite(size.Width)) size.Width = Math.Max(CellWidth, owner.ActualWidth);
        if (!double.IsFinite(size.Height)) size.Height = Math.Max(CellHeight, owner.ActualHeight);
        var grid = CardViewport.Measure(owner.Items.Count, size.Width, size.Height, CellWidth, CellHeight, _offset);
        // The vertical bar can appear between ScrollIntoView and arrange.
        // Compute the target row with the final column count, not the one
        // from the previous view (which could have just three pages).
        if (_pendingIndex >= 0 && _pendingIndex < owner.Items.Count)
        {
            var y = _pendingIndex / grid.Columns * CellHeight;
            var next = Math.Clamp(grid.Offset, y - Math.Max(0, size.Height - CellHeight), y);
            if (Math.Abs(next - grid.Offset) > .01)
                grid = CardViewport.Measure(owner.Items.Count, size.Width, size.Height, CellWidth, CellHeight, next);
        }
        var changed = grid != _grid || _viewport != size;
        _grid = grid;
        _offset = grid.Offset;
        _viewport = size;
        if (changed) ScrollOwner?.InvalidateScrollInfo();

        var children = InternalChildren;
        var gen = ItemContainerGenerator;
        for (int k = children.Count - 1; k >= 0; k--)
        {
            var pos = new GeneratorPosition(k, 0);
            var index = gen.IndexFromGeneratorPosition(pos);
            if (index >= grid.Start && index < grid.End) continue;
            gen.Remove(pos, 1);
            RemoveInternalChildRange(k, 1);
        }
        var start = gen.GeneratorPositionFromIndex(grid.Start);
        int at = start.Offset == 0 ? start.Index : start.Index + 1;
        if (grid.Start < grid.End)
        {
            using var generator = gen.StartAt(start, GeneratorDirection.Forward, true);
            for (int i = grid.Start; i < grid.End; i++, at++)
            {
                if (gen.GenerateNext(out bool created) is not UIElement item) break;
                if (created)
                {
                    if (at >= children.Count) AddInternalChild(item);
                    else InsertInternalChild(at, item);
                    gen.PrepareItemContainer(item);
                }
                item.Measure(new Size(CellWidth, CellHeight));
            }
        }
        return size;
    }

    protected override Size ArrangeOverride(Size size)
    {
        if (_pendingIndex >= _grid.Start && _pendingIndex < _grid.End) _pendingIndex = -1;
        for (int i = 0; i < InternalChildren.Count; ++i)
        {
            int index = i + _grid.Start;
            InternalChildren[i].Arrange(new Rect(index % _grid.Columns * CellWidth,
                index / _grid.Columns * CellHeight - _offset, CellWidth, CellHeight));
        }
        return size;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender, args);
        _pendingIndex = -1;
        if (args.ItemUICount > 0)
        {
            int pos = args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move
                ? args.OldPosition.Index : args.Position.Index;
            if (pos >= 0 && pos < InternalChildren.Count)
                RemoveInternalChildRange(pos, Math.Min(InternalChildren.Count - pos, args.ItemUICount));
        }
        InvalidateMeasure();
    }

    public ScrollViewer? ScrollOwner { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public double ExtentWidth => _viewport.Width;
    public double ExtentHeight => _grid.Extent;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => 0;
    public double VerticalOffset => _offset;

    public void SetVerticalOffset(double offset)
    {
        var next = Math.Clamp(offset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
        if (next == _offset || double.IsNaN(next)) return;
        _offset = next;
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }
    protected override void BringIndexIntoView(int index)
    {
        if (index < 0) return;
        _pendingIndex = index;
        InvalidateMeasure();
    }
    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (rectangle.IsEmpty || !IsAncestorOf(visual)) return Rect.Empty;
        var target = visual.TransformToAncestor(this).TransformBounds(rectangle);
        double old = _offset;
        if (target.Top < 0) SetVerticalOffset(old + target.Top);
        else if (target.Bottom > ViewportHeight) SetVerticalOffset(old + target.Bottom - ViewportHeight);
        target.Offset(0, old - _offset);
        return Rect.Intersect(target, new Rect(_viewport));
    }
    public void LineUp() => SetVerticalOffset(_offset - 32);
    public void LineDown() => SetVerticalOffset(_offset + 32);
    public void PageUp() => SetVerticalOffset(_offset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(_offset + ViewportHeight);
    public void MouseWheelUp() => SetVerticalOffset(_offset - 96);
    public void MouseWheelDown() => SetVerticalOffset(_offset + 96);
    public void SetHorizontalOffset(double offset) { }
    public void LineLeft() { }
    public void LineRight() { }
    public void PageLeft() { }
    public void PageRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
}
