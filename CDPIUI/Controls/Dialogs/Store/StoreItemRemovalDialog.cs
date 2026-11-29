using System.Threading.Tasks;
using CDPIUI.Helper.UserExperience;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CDPIUI.Controls.Dialogs.Store;

internal static class StoreItemRemovalDialog
{
    public static async Task ShowAsync(FrameworkElement owner)
    {
        XamlRoot root = owner.XamlRoot;
        if (root == null || !owner.IsLoaded)
            return;

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = EmergencyLocalization.Get("ErrorHappens"),
            Content = EmergencyLocalization.Get("StoreItemRemovalFailed"),
            CloseButtonText = EmergencyLocalization.Get("OkButtonText"),
        };
        await dialog.ShowQueuedAsync(() => owner.IsLoaded && owner.XamlRoot == root);
    }
}
