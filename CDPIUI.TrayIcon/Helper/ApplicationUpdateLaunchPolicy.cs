namespace CDPIUI.TrayIcon.Helper;

/// <summary>Identifies the tray's installed application updater and its pending replacement.</summary>
internal static class ApplicationUpdateLaunchPolicy
{
    internal const string UpdaterFileName = "Update.exe";
    internal const string PendingUpdaterFileName = "_Update.exe";

    internal static bool IsApplicationUpdater(
        string executablePath,
        string applicationDirectory,
        Func<string, (ulong Volume, ulong Low, ulong High)?> readIdentity)
    {
        if (string.IsNullOrWhiteSpace(applicationDirectory))
            throw new IOException("Cannot determine the application directory.");

        string selectedPath = Path.GetFullPath(executablePath);
        string updaterPath = Path.GetFullPath(Path.Combine(applicationDirectory, UpdaterFileName));
        string pendingPath = Path.GetFullPath(Path.Combine(applicationDirectory, PendingUpdaterFileName));

        if (string.Equals(selectedPath, updaterPath, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(selectedPath, pendingPath, StringComparison.OrdinalIgnoreCase))
            return true;

        // A second name for the same file has the same role. An unrelated component with
        // the same base name keeps its component role.
        var identity = readIdentity(selectedPath);
        return identity is not null &&
            (identity == readIdentity(updaterPath) || identity == readIdentity(pendingPath));
    }
}
