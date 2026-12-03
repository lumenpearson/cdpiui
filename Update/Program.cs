using System;
using System.Drawing;
using System.Windows.Forms;

namespace Update;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        Strings.Language = Localization.LocalePreference.FromArguments(args);
        if (UpdateLaunchPolicy.TryCreate(args, AppContext.BaseDirectory, out UpdateLaunchRequest request))
        {
            using var ownedRequest = request;
            InstallHelper.Instance.Init(ownedRequest, "CDPIUI_TrayIcon.exe");

            // The window layout has fixed sizes in pixels. As on .NET Framework without a
            // dpiAware manifest entry, Windows scales the window.
            Application.SetHighDpiMode(HighDpiMode.DpiUnaware);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // .NET 8 uses Segoe UI 9 pt as the default font. The window layout is made for the
            // .NET Framework default font, so keep it.
            Application.SetDefaultFont(new Font("Microsoft Sans Serif", 8.25F));
            Application.Run(new MainWindow());
        }
        else
        {
            MessageBox.Show(Strings.StartedWithoutArgumentsMessage,
                Strings.StartedWithoutArgumentsTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }
}
