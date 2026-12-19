using System;
using System.Collections.Generic;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using CDPIUI.Core.Security;
using CDPIUI.Shared.Basic.Filesystem;
using CDPIUI.Shared.Exceptions.Catalog;

namespace CDPIUI.Core.System;

internal class ZipService
{
    public static Task ExtractZip(
        string zipFilePath,
        string? zipFolderToUnpack,
        string extractTo,
        IEnumerable<string>? filesToSkip = null,
        bool isCatalogCheckRequired = false) =>
        ExtractZip(() => ZipFile.OpenRead(zipFilePath), zipFolderToUnpack, extractTo, filesToSkip, isCatalogCheckRequired);

    internal static Task ExtractZip(
        Stream source,
        string? zipFolderToUnpack,
        string extractTo,
        IEnumerable<string>? filesToSkip,
        bool isCatalogCheckRequired) =>
        ExtractZip(() => new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true),
            zipFolderToUnpack, extractTo, filesToSkip, isCatalogCheckRequired);

    private static async Task ExtractZip(
        Func<ZipArchive> openArchive,
        string? zipFolderToUnpack,
        string extractTo,
        IEnumerable<string>? filesToSkip,
        bool isCatalogCheckRequired)
    {
        if (!isCatalogCheckRequired)
        {
            await ExtractEntries(openArchive, zipFolderToUnpack, extractTo, filesToSkip, mergeTextFiles: true);
            return;
        }

        using VerifiedArchiveSnapshot snapshot = await ExtractVerifiedZip(
            openArchive, zipFolderToUnpack, extractTo, filesToSkip);
        snapshot.ExtractTo(extractTo);
    }

    /// <summary>
    /// Extracts and verifies a signed archive, then seals the exact held members into one immutable
    /// handle for parsing or later publication.
    /// </summary>
    internal static Task<VerifiedArchiveSnapshot> ExtractVerifiedZip(
        string zipFilePath,
        string? zipFolderToUnpack,
        string temporaryPathBase,
        IEnumerable<string>? filesToSkip = null) =>
        ExtractVerifiedZip(() => ZipFile.OpenRead(zipFilePath), zipFolderToUnpack, temporaryPathBase, filesToSkip);

    private static async Task<VerifiedArchiveSnapshot> ExtractVerifiedZip(
        Func<ZipArchive> openArchive,
        string? zipFolderToUnpack,
        string temporaryPathBase,
        IEnumerable<string>? filesToSkip)
    {
        string verifyDirectory = temporaryPathBase.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
            ".verify-" + Guid.NewGuid().ToString("N");
        try
        {
            await ExtractEntries(openArchive, zipFolderToUnpack, verifyDirectory, filesToSkip, mergeTextFiles: false);
            using VerifiedArchiveSource source = VerifiedArchiveSource.Open(verifyDirectory);
            await VerifyCatalog(source);
            string snapshotPath = verifyDirectory + ".snapshot-" + Guid.NewGuid().ToString("N");
            return source.Seal(snapshotPath);
        }
        finally
        {
            try
            {
                if (Directory.Exists(verifyDirectory))
                    Directory.Delete(verifyDirectory, recursive: true);
            }
            catch (Exception ex)
            {
                Basic.Logger.Instance.CreateWarningLog(nameof(ZipService), $"Cannot delete the verification folder {verifyDirectory}: {ex.Message}");
            }
        }
    }

    private static async Task ExtractEntries(
        Func<ZipArchive> openArchive,
        string? zipFolderToUnpack,
        string extractTo,
        IEnumerable<string>? filesToSkip,
        bool mergeTextFiles
    )
    {
        if (!Directory.Exists(extractTo))
            Directory.CreateDirectory(extractTo);

        using var archive = openArchive();
        await ExtractEntries(archive, zipFolderToUnpack, extractTo, filesToSkip, mergeTextFiles);
    }

    internal static async Task ExtractVerifiedZipAsync(
        Stream verifiedArchive, string? zipFolderToUnpack, string extractTo, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var archive = new ZipArchive(verifiedArchive, ZipArchiveMode.Read, leaveOpen: true);
        await ExtractEntries(archive, zipFolderToUnpack, extractTo, filesToSkip: null, mergeTextFiles: false,
            createNewFiles: true, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExtractEntries(
        ZipArchive archive, string? zipFolderToUnpack, string extractTo, IEnumerable<string>? filesToSkip,
        bool mergeTextFiles, bool createNewFiles = false, CancellationToken cancellationToken = default)
    {
        filesToSkip ??= Enumerable.Empty<string>();
        var entries = archive.Entries;
        ArchivePaths.EnsureWithinLimits(entries);

        var patternSegments = GetPatternSegments(zipFolderToUnpack);
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = GetRelativePathOrNull(entry, patternSegments);
            if (relativePath == null || ShouldSkip(relativePath, filesToSkip))
                continue;

            var destinationPath = PrepareDestination(extractTo, relativePath);
            if (mergeTextFiles
                && relativePath.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                && File.Exists(destinationPath))
            {
                await MergeTextFileAsync(entry, extractTo, destinationPath);
                continue;
            }

            if (entry.FullName.EndsWith("/"))
            {
                if (!Directory.Exists(destinationPath))
                    Directory.CreateDirectory(destinationPath);
            }
            else if (createNewFiles)
            {
                await ExtractVerifiedEntryAsync(entry, destinationPath, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                ArchivePaths.ExtractToFileBounded(entry, destinationPath);
            }
        }
    }

    private static async Task ExtractVerifiedEntryAsync(ZipArchiveEntry entry, string destination, CancellationToken cancellationToken)
    {
        using Stream source = entry.Open();
        await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            64 * 1024, FileOptions.Asynchronous);
        var buffer = new byte[64 * 1024];
        long remaining = entry.Length;
        while (remaining > 0)
        {
            int count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), cancellationToken)
                .ConfigureAwait(false);
            if (count == 0)
                throw new InvalidDataException("The Store v2 ZIP entry ended before its declared length.");

            await target.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            remaining -= count;
        }

        if (await source.ReadAsync(buffer.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) != 0)
            throw new InvalidDataException("The Store v2 ZIP entry exceeded its declared length.");
    }

    private static string[] GetPatternSegments(string? zipFolderToUnpack)
    {
        if (zipFolderToUnpack == null || zipFolderToUnpack == "/")
            zipFolderToUnpack = string.Empty;
        else if (zipFolderToUnpack.EndsWith("/"))
            zipFolderToUnpack = zipFolderToUnpack.TrimEnd('/');

        return string.IsNullOrEmpty(zipFolderToUnpack)
            ? Array.Empty<string>()
            : zipFolderToUnpack.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// Returns the entry path below the folder pattern, or null when the entry is outside the
    /// pattern or is the pattern folder itself. A "$ANY" pattern segment matches any segment.
    /// </summary>
    private static string? GetRelativePathOrNull(ZipArchiveEntry entry, string[] patternSegments)
    {
        var entryPath = entry.FullName.Replace('\\', '/').TrimStart('/');
        var entrySegments = entryPath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);

        if (!MatchesPattern(entrySegments, patternSegments))
            return null;

        var relativeSegments = entrySegments.Skip(patternSegments.Length).ToArray();
        var relativePath = string.Join("/", relativeSegments).TrimStart('/');
        return string.IsNullOrEmpty(relativePath) ? null : relativePath;
    }

    private static bool MatchesPattern(string[] entrySegments, string[] patternSegments)
    {
        if (entrySegments.Length < patternSegments.Length)
            return false;

        for (int i = 0; i < patternSegments.Length; i++)
        {
            var pat = patternSegments[i];
            if (pat == "$ANY")
                continue;

            if (!string.Equals(pat, entrySegments[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    // "*.ext" skips by extension; any other value skips paths that contain it.
    private static bool ShouldSkip(string relativePath, IEnumerable<string> filesToSkip) =>
        filesToSkip.Any(skip => skip.StartsWith("*.")
            ? relativePath.EndsWith(skip.Substring(1), StringComparison.OrdinalIgnoreCase)
            : relativePath.Contains(skip, StringComparison.OrdinalIgnoreCase));

    private static string PrepareDestination(string extractTo, string relativePath)
    {
        var destinationPath = ArchivePaths.GetDestinationOrThrow(extractTo, relativePath);
        ArchivePaths.EnsureNoReparsePoints(extractTo, destinationPath);
        var destinationDir = Path.GetDirectoryName(destinationPath);
        if (!Directory.Exists(destinationDir) && !string.IsNullOrEmpty(destinationDir))
            Directory.CreateDirectory(destinationDir);
        return destinationPath;
    }

    private static async Task MergeTextFileAsync(ZipArchiveEntry entry, string extractTo, string destinationPath)
    {
        // A list can have a saved original. Merge into that backup only after it passes the path check.
        string backupPath = destinationPath + ".bak";
        if (File.Exists(backupPath))
        {
            ArchivePaths.EnsureNoReparsePoints(extractTo, backupPath);
            if (OperatingSystem.IsWindows())
            {
                using var backup = WindowsBackupFile.Open(extractTo, backupPath);
                await MergeHeldBackupAsync(entry, backup);
                return;
            }
            destinationPath = backupPath;
        }

        var destLines = new HashSet<string>(
            File.ReadLines(destinationPath).Select(line => line.Trim()), StringComparer.Ordinal);
        bool endsWithNewLine;
        using (var existing = File.OpenRead(destinationPath))
            endsWithNewLine = EndsWithNewLine(existing);

        List<string> newLines = await ReadNewLinesAsync(entry, destLines);
        if (newLines.Count > 0)
        {
            using var writer = File.AppendText(destinationPath);
            await AppendLinesAsync(writer, newLines, endsWithNewLine);
        }
    }

    private static async Task MergeHeldBackupAsync(ZipArchiveEntry entry, WindowsBackupFile backup)
    {
        FileStream stream = backup.Stream;
        var destLines = new HashSet<string>(StringComparer.Ordinal);
        using (var reader = new StreamReader(stream, leaveOpen: true))
        {
            string? line;
            while ((line = reader.ReadLine()) != null)
                destLines.Add(line.Trim());
        }

        List<string> newLines = await ReadNewLinesAsync(entry, destLines);
        if (newLines.Count == 0)
            return;

        bool endsWithNewLine = EndsWithNewLine(stream);
        stream.Seek(0, SeekOrigin.End);
        backup.ValidateForAppend();
        using var writer = new StreamWriter(stream, leaveOpen: true);
        await AppendLinesAsync(writer, newLines, endsWithNewLine);
    }

    private static async Task<List<string>> ReadNewLinesAsync(ZipArchiveEntry entry, HashSet<string> destLines)
    {
        // Compare whole lines. "t.co" is new even if the list already has "reddit.com".
        var newLines = new List<string>();
        using var reader = new StreamReader(entry.Open());
        string? line;
        while ((line = await reader.ReadLineAsync()) != null)
        {
            string key = line.Trim();
            if (key.Length > 0 && destLines.Add(key))
                newLines.Add(line);
        }
        return newLines;
    }

    private static async Task AppendLinesAsync(StreamWriter writer, List<string> lines, bool endsWithNewLine)
    {
        if (!endsWithNewLine)
            await writer.WriteLineAsync();
        foreach (string line in lines)
            await writer.WriteLineAsync(line);
    }

    private static bool EndsWithNewLine(Stream existing)
    {
        if (existing.Length == 0)
            return true;
        existing.Seek(-1, SeekOrigin.End);
        return existing.ReadByte() == '\n';
    }

    private static async Task VerifyCatalog(VerifiedArchiveSource source)
    {
        CatalogCheckResult catalogCheckResult = await CertificateCheck.CheckHeldCatalog(source);
        switch (catalogCheckResult)
        {
            case CatalogCheckResult.Success:
                return;
            case CatalogCheckResult.FailureNoSignature:
                throw new CatalogNoSignature("Catalog file isn't signed");
            case CatalogCheckResult.FailureNotTrustedSignature:
                throw new CatalogNoSignature("Signature not trusted");
            case CatalogCheckResult.FailureNotValid:
                throw new CatalogInvalid();
            default:
                throw new CatalogInvalid("Unknown");
        }
    }
}
