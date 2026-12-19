using System.Diagnostics;
using CDPIUI.Shared.Security;

namespace CDPIUI.TrayIcon.Helper;

internal static class UpdatePackageHandoff
{
    internal static async Task<bool> TryLaunchVerifiedAsync(
        string stagedFile, Func<string, Task<bool>> verify, Func<string, Process?> launch, Action<string> release)
    {
        // Do not remove a path we could not bind or a copy a consumer might already be using.
        bool releaseUnused = false;
        try
        {
            using var parents = ExecutableLease.CreateEmpty();
            using FileStream held = parents.OpenReadWithHeldParents(stagedFile);
            releaseUnused = true;
            if (!await verify(stagedFile))
                return false;

            bool msi = Path.GetExtension(stagedFile).Equals(".msi", StringComparison.OrdinalIgnoreCase);
            if (msi)
                PackageStaging.MarkInstallerPending(stagedFile);

            // A launch exception leaves the outcome unknown. Only a null result confirms no start.
            releaseUnused = false;
            using Process? process = launch(stagedFile);
            releaseUnused = process is null;
            if (msi && process != null)
                PackageStaging.RecordMsiClient(stagedFile, process);
            return process is not null;
        }
        finally
        {
            if (releaseUnused)
                release(stagedFile);
        }
    }
}
