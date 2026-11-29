using System.Diagnostics;

namespace CDPIUI.TrayIcon.Helper;

internal static class UpdatePackageHandoff
{
    internal static bool TryLaunch(string stagedFile, Func<Process?> launch, Action<string> release)
    {
        using Process? process = launch();
        if (process is not null)
            return true;

        release(stagedFile);
        return false;
    }
}
