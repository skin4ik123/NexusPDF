using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NexusPdf.App.Desktop.ViewModels;
using NexusPdf.Ux;

namespace NexusPdf.App.Desktop.Views;

public partial class MainWindow
{
    private DocumentViewModel? _editingZoomFor;

    private void OnZoomBoxMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Preserve the initial select-all even when focus came from a mouse click.
        if (e.ClickCount == 1 && !ZoomBox.IsKeyboardFocused && ZoomBox.Focus())
            e.Handled = true;
    }

    private void OnZoomBoxFocused(object sender, KeyboardFocusChangedEventArgs e)
    {
        _editingZoomFor = ViewModel.ActiveDocument;
        ZoomBox.SelectAll();
    }

    private void OnZoomBoxBlurred(object sender, KeyboardFocusChangedEventArgs e)
    {
        // An untouched rounded percentage must not switch a fitted page to manual.
        if (_editingZoomFor is { } doc && ReferenceEquals(doc, ViewModel.ActiveDocument)
            && ZoomBox.Text != doc.ZoomPercentText && ZoomSteps.TryParsePercent(ZoomBox.Text, out var value))
            doc.SetZoom(value);
        _editingZoomFor = null;
        RefreshZoomBox();
    }

    private void RefreshZoomBox() =>
        ZoomBox.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();

    private void OnZoomBoxDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        ViewModel.ActiveDocument?.SetZoom(1);
        RefreshZoomBox();
        Keyboard.Focus(this);
        e.Handled = true;
    }

    private void OnZoomBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F4 || (e.SystemKey == Key.Down && Keyboard.Modifiers == ModifierKeys.Alt))
        {
            OpenZoomMenu();
        }
        else if (e.Key is Key.Enter or Key.Escape)
        {
            if (e.Key == Key.Enter && ZoomSteps.TryParsePercent(ZoomBox.Text, out var value))
                ViewModel.ActiveDocument?.SetZoom(value);
            RefreshZoomBox();
            Keyboard.Focus(this);
        }
        else return;
        e.Handled = true;
    }

    private void OnZoomPresetsLoaded(object sender, RoutedEventArgs e)
    {
        var menu = ZoomPresets.ContextMenu!;
        if (menu.Items.Count != 0) return;
        foreach (int percent in ZoomSteps.Presets)
        {
            var item = new MenuItem { Header = $"{percent}%", Tag = percent, IsCheckable = true };
            item.Click += (_, _) => ViewModel.ActiveDocument?.SetZoom(percent / 100d);
            menu.Items.Add(item);
        }
    }

    private void OnZoomMenuOpened(object sender, RoutedEventArgs e)
    {
        foreach (MenuItem item in ZoomPresets.ContextMenu!.Items)
            item.IsChecked = ViewModel.ActiveDocument?.Zoom == (int)item.Tag / 100d;
    }

    private void OnZoomPresetsClick(object sender, RoutedEventArgs e) => OpenZoomMenu();

    private void OpenZoomMenu()
    {
        var menu = ZoomPresets.ContextMenu!;
        menu.PlacementTarget = ZoomBox;
        menu.IsOpen = true;
    }
}
