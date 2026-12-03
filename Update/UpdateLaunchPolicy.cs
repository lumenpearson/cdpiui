using System;
using System.IO;

namespace Update;

internal sealed class UpdateLaunchRequest : IDisposable
{
    public UpdateLaunchRequest(FileStream archive, string destinationPath)
    {
        Archive = archive;
        DestinationPath = destinationPath;
    }

    internal FileStream Archive { get; }
    public string DestinationPath { get; }

    public void Dispose() => Archive.Dispose();
}

/// <summary>
/// Accepts only the capability-specific command emitted after the elevated tray stages and
/// authenticates an update package. The protected staging location seals the verified bytes
/// from the desktop user, and the updater destination is always its own application directory.
/// </summary>
internal static class UpdateLaunchPolicy
{
    private const string ArchiveOption = "--directory-to-zip";
    private const string DestinationOption = "--destination-directory";
    private const string LanguageOption = "--language";
    private const string StagingDirectoryName = ".staging";

    public static bool TryCreate(
        string[] arguments,
        string applicationDirectory,
        out UpdateLaunchRequest request) =>
        TryCreate(arguments, applicationDirectory, Environment.ProcessPath,
            PrivilegedPathTrust.IsProtectedApplicationDirectory, out request);

    internal static bool TryCreate(
        string[] arguments,
        string applicationDirectory,
        string executablePath,
        Func<string, string[], bool> isProtectedDirectory,
        out UpdateLaunchRequest request)
    {
        request = null;
        string archive = null;
        string destination = null;
        bool languageSeen = false;

        for (int index = 0; index < arguments.Length; index++)
        {
            string option = arguments[index];
            if (option == ArchiveOption)
            {
                if (archive != null || index + 1 >= arguments.Length)
                    return false;
                archive = arguments[++index].Trim('"');
            }
            else if (option == DestinationOption)
            {
                if (destination != null || index + 1 >= arguments.Length)
                    return false;
                destination = arguments[++index].Trim('"');
            }
            else if (option == LanguageOption)
            {
                if (languageSeen || index + 1 >= arguments.Length)
                    return false;
                languageSeen = true;
                index++;
            }
            else
            {
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(archive) || string.IsNullOrWhiteSpace(destination))
            return false;

        FileStream heldArchive = null;
        try
        {
            string applicationPath = NormalizeDirectory(applicationDirectory);
            if (!IsExpectedUpdater(executablePath, applicationPath))
                return false;
            if (!string.Equals(NormalizeDirectory(destination), applicationPath, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!isProtectedDirectory(applicationPath, [executablePath, Path.Combine(applicationPath, "CDPIUI_TrayIcon.exe")]))
                return false;

            string archivePath = Path.GetFullPath(archive);
            string stagingPath = Path.Combine(applicationPath, StagingDirectoryName);
            if (!HasStagedPackageShape(archivePath, stagingPath))
                return false;

            string sealPath = UpdatePackageSeal.GetPath(archivePath);
            // These checks include the .staging root, its GUID directory and both files.
            ArchivePaths.EnsureNoReparsePoints(applicationPath, archivePath);
            ArchivePaths.EnsureNoReparsePoints(applicationPath, sealPath);
            if (!isProtectedDirectory(Path.GetDirectoryName(archivePath), [archivePath, sealPath]))
                return false;

            heldArchive = File.Open(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!UpdatePackageSeal.TryConsume(archivePath, heldArchive))
                return false;
            request = new UpdateLaunchRequest(heldArchive, applicationPath);
            heldArchive = null;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidDataException or IOException or
            NotSupportedException or System.Security.Cryptography.CryptographicException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            heldArchive?.Dispose();
        }
    }

    private static string NormalizeDirectory(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsExpectedUpdater(string executablePath, string applicationPath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return false;

        string fullExecutable = Path.GetFullPath(executablePath);
        string fileName = Path.GetFileName(fullExecutable).TrimEnd(' ', '.');
        string executableDirectory = Path.GetDirectoryName(fullExecutable);
        return string.Equals(fileName, "Update.exe", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(NormalizeDirectory(executableDirectory), applicationPath, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasStagedPackageShape(string archivePath, string stagingPath)
    {
        string relativePath = Path.GetRelativePath(stagingPath, archivePath);
        if (Path.IsPathRooted(relativePath))
            return false;

        string[] parts = relativePath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 &&
            Guid.TryParseExact(parts[0], "N", out _) &&
            string.Equals(parts[1], Path.GetFileName(archivePath), StringComparison.Ordinal);
    }
}
