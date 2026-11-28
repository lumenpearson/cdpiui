using System;
using System.Collections.Generic;
using System.Diagnostics;
using CDPIUI.Core.Basic;
using CDPIUI.Core.Data;
using CDPIUI.Core.Store.ViewModels;
using CDPIUI.Core.System;
using CDPIUI.Helper;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CDPIUI.Controls.Dialogs.Store;

public sealed partial class AcceptLicenseContentDialog : ContentDialog
{
    public List<ItemLicenseModel> Licenses = [];

    public AcceptLicenseContentDialog()
    {
        InitializeComponent();
        this.DataContext = this;
    }

    private void HyperlinkButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is HyperlinkButton { Tag: string target })
        {
            _ = StoreLicenseLink.OpenAsync(
                target, Directories.StoreRepoCacheDirectory, Directories.StoreItemsDirectory,
                UrlOpenHelper.LaunchUrl, OpenLicenseText);
        }
    }

    private static void OpenLicenseText(string path)
    {
        try
        {
            // Pass the local license to the known text viewer as a literal file argument.
            var startInfo = new ProcessStartInfo(ShellHelper.NotepadPath) { UseShellExecute = false };
            startInfo.ArgumentList.Add(path);
            using var process = Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            Logger.Instance.CreateErrorLog(nameof(AcceptLicenseContentDialog), ex.ToString());
        }
    }
}
