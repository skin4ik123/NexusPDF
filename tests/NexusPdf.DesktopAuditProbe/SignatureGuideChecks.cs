using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using NexusPdf.App.Desktop.Services;
using NexusPdf.App.Desktop.Views;
using NexusPdf.Pdf.Abstractions;

internal static partial class Program
{
    private static async Task VerifySignatureGuideAsync()
    {
        var doc = _document;
        var model = doc.Document.Session.Model;
        var before = model.Pages.Select(p => p.OverlayList.Count).ToArray();
        var originalDirty = doc.IsDirty;
        var pixels = new byte[] { 200, 60, 30, 255, 200, 60, 30, 255, 200, 60, 30, 255, 200, 60, 30, 255 };
        var image = new LoadedImage(pixels, 4, 1);
        var options = new MarkOptions(image, 24, ImageLayer.Multiply, 205) { GuidePlacement = true };
        var guide = new SignatureGuideDialog(doc, options) { Owner = _main, Width = 840, Height = 600 };
        T ControlOf<T>(string name) where T : FrameworkElement => (T)guide.FindName(name);
        void Click(string name)
        {
            var button = ControlOf<Button>(name);
            Require(button.IsEnabled, "Signature guide enables " + name);
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }
        async Task Ready(int index) => await AwaitCheck(() =>
            ControlOf<ListBox>("Pages").SelectedIndex == index &&
            ControlOf<Canvas>("Sheet").IsVisible && ControlOf<Image>("Preview").Source != null,
            "Signature guide displays the selected sheet " + (index + 1));
        try
        {
            guide.Show();
            await Ready(0);
            var range = ControlOf<TextBox>("RangeBox");
            range.Text = "1,1,2,3";
            Click("Review");
            await Ready(0);
            Require(ControlOf<ListBox>("Pages").Items.Count == 3, "Repeated page numbers never duplicate a signature");
            range.Text = "1-3";
            Require(ControlOf<Image>("Preview").Source == null, "Editing the range clears the previous preview");
            Click("Review");
            await Ready(0);
            guide.MoveMarkTo(180, 145);
            Require(ControlOf<TextBlock>("Alert").Text.Length > 0, "Ink detector warns before covering fixture content");
            guide.MoveMarkTo(160, 480);
            Click("Accept");
            await Ready(1);
            Click("Skip");
            await Ready(2);
            guide.MoveMarkTo(280, 525);
            Require(!ControlOf<Button>("ApplyMarks").IsEnabled && originalDirty == doc.IsDirty,
                "No edits until all placements have been reviewed");
            Click("Accept");
            Require(ControlOf<Button>("ApplyMarks").IsEnabled, "Accepted and skipped pages allow placement");
            guide.MoveMarkTo(280, 520);
            Require(!ControlOf<Button>("ApplyMarks").IsEnabled, "Moving a confirmed mark requires review again");
            Click("Accept");
            Click("ApplyMarks");
            Require(!guide.IsVisible && model.Pages[0].OverlayList.Count == before[0] + 1 &&
                model.Pages[1].OverlayList.Count == before[1] && model.Pages[2].OverlayList.Count == before[2] + 1 &&
                model.Pages[2].OverlayList.Last() is ImageOverlay { Opacity: 205, Layer: ImageLayer.Multiply },
                "Confirmed signatures are applied together and skipped pages stay untouched");
            doc.UndoCommand.Execute(null);
            Require(originalDirty == doc.IsDirty && model.Pages.Select(p => p.OverlayList.Count).SequenceEqual(before),
                "One undo removes the entire signature batch");
        }
        finally
        {
            if (guide.IsVisible) guide.Close();
        }
    }
}
