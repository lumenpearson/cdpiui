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

        // The separate name policy also reserves the updater names for distinct files.
        // Only the maintenance targets may legitimately be absent during replacement.
        var identity = readIdentity(selectedPath) ??
            throw new FileNotFoundException("Cannot identify the selected program.", selectedPath);
        return identity == readIdentity(updaterPath) || identity == readIdentity(pendingPath);
    }
}
