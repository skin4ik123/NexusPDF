using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using NexusPdf.App.Desktop.ViewModels;
using NexusPdf.Printing;

namespace NexusPdf.App.Desktop.Views;

/// <summary>One shortcut per preview side, even for a blank duplex reverse.</summary>
public partial class SheetNavigator : UserControl
{
    private readonly RadioButton[] _neighbors = new RadioButton[7];
    private PrintCenterViewModel? _model;

    public SheetNavigator()
    {
        InitializeComponent();
        // Reuse a bounded set of buttons, including when jumping across thousands of sheets.
        for (int i = 0; i < _neighbors.Length; i++)
        {
            var button = new RadioButton { Style = First.Style };
            button.Click += OnSideClick;
            Strip.Children.Insert(2 + i, button);
            _neighbors[i] = button;
        }
        Loaded += (_, _) => Connect(DataContext as PrintCenterViewModel);
        Unloaded += (_, _) => Connect(null);
        DataContextChanged += (_, _) => { if (IsLoaded) Connect(DataContext as PrintCenterViewModel); };
        SizeChanged += (_, e) => { if (e.WidthChanged) Refresh(); };
    }

    private void Connect(PrintCenterViewModel? model)
    {
        if (_model != null)
        {
            _model.PropertyChanged -= OnModelChanged;
            _model.Sheets.CollectionChanged -= OnSidesChanged;
        }
        _model = model;
        if (_model != null)
        {
            _model.PropertyChanged += OnModelChanged;
            _model.Sheets.CollectionChanged += OnSidesChanged;
        }
        Refresh();
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(PrintCenterViewModel.SelectedSheetIndex)) Refresh();
    }

    private void OnSidesChanged(object? sender, NotifyCollectionChangedEventArgs args) => Refresh();

    private void Refresh()
    {
        var model = _model;
        if (model == null || model.Sheets.Count < 2)
        {
            Visibility = Visibility.Collapsed;
            return;
        }

        Visibility = Visibility.Visible;
        int count = model.Sheets.Count;
        int selected = Math.Clamp(model.SelectedSheetIndex, 0, count - 1);
        bool duplex = model.Duplex != DuplexMode.Simplex;
        int digits = (duplex ? (count + 1) / 2 : count).ToString().Length;
        int width = Math.Max(30, 12 + 8 * digits + (duplex ? 11 : 0));
        // Reserve both end stops and two ellipses before choosing the window.
        double capacity = (ActualWidth - 36) / (width + 4);
        int middle = count <= _neighbors.Length + 2 && count * (width + 4) <= ActualWidth
            ? count - 2
            : Math.Min(count - 2, capacity >= 9 ? 7 : capacity >= 7 ? 5 : capacity >= 5 ? 3 : 1);
        int start = Math.Clamp(selected - middle / 2, 1, count - 1 - middle);
        Before.Visibility = start > 1 ? Visibility.Visible : Visibility.Collapsed;
        After.Visibility = start + middle < count - 1 ? Visibility.Visible : Visibility.Collapsed;
        Assign(First, 0);
        Assign(Last, count - 1);
        for (int i = 0; i < _neighbors.Length; i++)
        {
            var button = _neighbors[i];
            button.Visibility = i < middle ? Visibility.Visible : Visibility.Collapsed;
            if (i < middle) Assign(button, start + i);
            else button.IsChecked = false;
        }

        void Assign(RadioButton button, int index)
        {
            var caption = model.Sheets[index].Caption;
            button.Tag = index;
            button.MinWidth = width;
            button.Content = duplex ? $"{index / 2 + 1}{(index % 2 == 0 ? "A" : "B")}" : (index + 1).ToString();
            button.ToolTip = caption;
            AutomationProperties.SetName(button, caption);
            button.IsChecked = index == selected;
            button.IsTabStop = index == selected;
        }
    }

    private void OnSideClick(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: int side }) SelectSide(side);
    }

    private void OnNavigationKey(object sender, KeyEventArgs e)
    {
        if (_model == null || Keyboard.Modifiers != ModifierKeys.None) return;
        int side = e.Key switch
        {
            Key.Left => _model.SelectedSheetIndex - 1,
            Key.Right => _model.SelectedSheetIndex + 1,
            Key.Home => 0,
            Key.End => _model.Sheets.Count - 1,
            _ => -1,
        };
        if (side < 0 || side >= _model.Sheets.Count) return;
        e.Handled = true;
        SelectSide(side);
    }

    private void SelectSide(int side)
    {
        if (_model == null || side < 0 || side >= _model.Sheets.Count) return;
        _model.SelectedSheetIndex = side;
        if (Strip.IsKeyboardFocusWithin)
            Strip.Children.OfType<RadioButton>().FirstOrDefault(b => b.IsChecked == true)?.Focus();
    }
}
