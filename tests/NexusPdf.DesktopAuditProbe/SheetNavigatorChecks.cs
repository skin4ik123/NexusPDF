using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NexusPdf.App.Desktop.ViewModels;
using NexusPdf.App.Desktop.Views;
using NexusPdf.Printing;

internal static partial class Program
{
    private static void VerifySheetNavigator(Window window, string name)
    {
        var model = (PrintCenterViewModel)window.DataContext;
        var navigator = Descendants(window).OfType<SheetNavigator>().Single();
        var originalSide = model.SelectedSheetIndex;
        var originalDuplex = model.Duplex;
        var originalScale = model.PosterScalePercent;

        RadioButton[] Sides()
        {
            window.UpdateLayout();
            return Descendants(navigator).OfType<RadioButton>().Where(b => b.IsVisible).ToArray();
        }

        try
        {
            var sides = Sides();
            Require(FitsWindow(window, navigator) && navigator.ActualHeight <= 38 &&
                    sides.Length == 3 && sides[originalSide].IsChecked == true &&
                    sides.Select(AutomationProperties.GetName).SequenceEqual(model.Sheets.Select(s => s.Caption)),
                name + " offers labelled sheet shortcuts and indicates the current preview");
            var plan = model.Plan;
            Press(sides[^1]);
            Require(model.SelectedSheetIndex == 2 && sides[^1].IsChecked == true && ReferenceEquals(model.Plan, plan),
                name + " last sheet shortcut changes only the preview");
            model.Scope = PageScope.CurrentPage;
            Require(navigator.Visibility == Visibility.Collapsed, name + " hides shortcuts for a single side");
            model.Scope = PageScope.All;
            model.Duplex = DuplexMode.Manual;
            sides = Sides();
            Require(sides.Length == 4 && !Equals(sides[0].Content, sides[1].Content) &&
                    AutomationProperties.GetName(sides[^1]) == model.Sheets[^1].Caption,
                name + " gives each side its own shortcut, including the final blank back");
            Press(sides[^1]);
            Require(model.SelectedSheetIndex == 3 && model.Plan?.Sheets.Count == 3,
                name + " previewing a blank back does not append a printed page");
            Press(sides[0]);
            model.Duplex = DuplexMode.Simplex;
            model.PosterScalePercent = 600;
            model.Imposition = ImpositionMode.Poster;
            int center = model.Sheets.Count / 2;
            model.SelectedSheetIndex = center;
            sides = Sides();
            Require(model.Sheets.Count > 9 && sides.Length is >= 3 and <= 9 &&
                    Equals(sides[0].Tag, 0) && Equals(sides[^1].Tag, model.Sheets.Count - 1) &&
                    sides.Any(b => Equals(b.Tag, center) && b.IsChecked == true),
                name + " limits the poster strip while keeping both endpoints and the selected side");
        }
        finally
        {
            model.Imposition = ImpositionMode.Single;
            model.PosterScalePercent = originalScale;
            model.Duplex = originalDuplex;
            model.SelectedSheetIndex = originalSide;
        }
    }
}
