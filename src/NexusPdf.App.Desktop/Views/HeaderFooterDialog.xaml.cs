using System.Globalization;
using System.Windows;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.Application;
using NexusPdf.Domain;

namespace NexusPdf.App.Desktop.Views;

public partial class HeaderFooterDialog : Window
{
    private readonly int _pageCount;
    private HeaderFooterOptions? _result;

    private HeaderFooterDialog(int pageCount)
    {
        _pageCount = pageCount;
        InitializeComponent();
        TemplateLanguage.SelectedValue = Loc.CurrentLanguage;
    }

    private string _automaticTemplate = "";

    private void OnLanguageChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (TemplateBox == null || TemplateLanguage.SelectedValue is not string code) return;
        var untouched = TemplateBox.Text == _automaticTemplate;
        _automaticTemplate = Loc.GetInLanguage(code, "HFDefaultTemplate");
        if (untouched) TemplateBox.Text = _automaticTemplate;
    }

    private void OnUseTemplate(object sender, RoutedEventArgs e)
    {
        if (TemplateBox.Text.Length != 0 && TemplateBox.Text != _automaticTemplate &&
            MessageBox.Show(this, Loc.Get("HFReplaceHint"), Title, MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        TemplateBox.Text = _automaticTemplate;
    }

    public static HeaderFooterOptions? Show(Window? owner, int pageCount)
    {
        var dialog = new HeaderFooterDialog(pageCount) { Owner = owner };
        dialog.ShowDialog();
        return dialog._result;
    }

    private void OnApply(object sender, RoutedEventArgs e)
    {
        ErrorLabel.Visibility = Visibility.Collapsed;

        if (TemplateBox.Text.Trim().Length == 0)
        {
            ShowError(Loc.Get("AtTextEmpty"));
            return;
        }
        if (!double.TryParse(SizeBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var size) &&
            !double.TryParse(SizeBox.Text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out size) ||
            !(size is >= 4 and <= 72)) // отрицание отсекает и NaN
        {
            ShowError(Loc.Get("FontSizeInvalid"));
            return;
        }

        IReadOnlyList<int> indices;
        if (string.IsNullOrWhiteSpace(RangeBox.Text))
        {
            indices = Enumerable.Range(0, _pageCount).ToArray();
        }
        else if (!PageRange.TryParse(RangeBox.Text, _pageCount, out indices, out _))
        {
            ShowError(Loc.F("ExcelRangeInvalid", _pageCount));
            return;
        }

        _result = new HeaderFooterOptions(
            TemplateBox.Text,
            TopRadio.IsChecked == true ? DecorPosition.Top : DecorPosition.Bottom,
            LeftRadio.IsChecked == true ? DecorAlignment.Left
                : RightRadio.IsChecked == true ? DecorAlignment.Right
                : DecorAlignment.Center,
            size,
            indices,
            SkipFirstCheck.IsChecked == true);
        DialogResult = true;
    }

    private void ShowError(string message)
    {
        ErrorLabel.Text = message;
        ErrorLabel.Visibility = Visibility.Visible;
    }
}
