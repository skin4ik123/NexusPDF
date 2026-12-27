using System.Windows;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.Services;
using NexusPdf.App.Desktop.ViewModels;
using NexusPdf.Printing;

namespace NexusPdf.App.Desktop.Views;

public partial class PrintCenterDialog
{
    internal static void RunRegion(Window owner, DocumentViewModel region, AppServices services, bool actualSize)
    {
        var dialog = new PrintCenterDialog(region, services, null)
        {
            Owner = owner,
            Title = Loc.Get("PrintCenterTitle") + " · " + Loc.Get("IxCapture")
        };
        // Start from a built-in one-page profile, not the source document's
        // booklet, page filter, prepress marks or copy count.
        var profileName = actualSize ? "ActualSize" : "FitToSheet";
        var model = dialog._model;
        model.IsRegionPrint = true;
        // User profiles can shadow a built-in name. Never apply the shadow
        // silently or claim that the custom profile is selected.
        var preset = BuiltInPrintProfiles.All.Single(p => p.Name == profileName);
        model.SelectedProfile = preset;
        if (!model.Profiles.Contains(preset)) model.SelectedProfile = null;
        model.Orientation = OrientationMode.Automatic;
        dialog.ShowDialog();
    }
}
