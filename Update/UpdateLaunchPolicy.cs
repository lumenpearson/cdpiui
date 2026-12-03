using System;
using System.IO;

namespace Update;

internal sealed class UpdateLaunchRequest
{
    public UpdateLaunchRequest(string archivePath, string destinationPath)
    {
        ArchivePath = archivePath;
        DestinationPath = destinationPath;
    }

    public string ArchivePath { get; }
    public string DestinationPath { get; }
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
        TryCreate(arguments, applicationDirectory, Environment.ProcessPath, out request);

    internal static bool TryCreate(
        string[] arguments,
        string applicationDirectory,
        string executablePath,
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

        try
        {
            string applicationPath = NormalizeDirectory(applicationDirectory);
            if (!IsExpectedUpdater(executablePath, applicationPath))
                return false;
            if (!string.Equals(NormalizeDirectory(destination), applicationPath, StringComparison.OrdinalIgnoreCase))
                return false;

            string archivePath = Path.GetFullPath(archive);
            string stagingPath = Path.Combine(applicationPath, StagingDirectoryName);
            if (!HasStagedPackageShape(archivePath, stagingPath) || !File.Exists(archivePath))
                return false;

            string sealPath = UpdatePackageSeal.GetPath(archivePath);
            // These checks include the .staging root, its GUID directory and both files.
            ArchivePaths.EnsureNoReparsePoints(applicationPath, archivePath);
            ArchivePaths.EnsureNoReparsePoints(applicationPath, sealPath);
            if (!UpdatePackageSeal.TryConsume(archivePath))
                return false;
            request = new UpdateLaunchRequest(archivePath, applicationPath);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidDataException or IOException or
            NotSupportedException or System.Security.Cryptography.CryptographicException or UnauthorizedAccessException)
        {
            return false;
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
