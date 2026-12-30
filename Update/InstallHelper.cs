using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Update;

public class InstallHelper
{
    private const string TrustedOwner = "O:BA";
    private const string WorkingDirectoryDacl = "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";
    private const string StagedFileDacl = "O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)";
    private const string ApplyMarkerName = ".update-in-progress";
    private const string StagingDirectoryName = ".update-staging";
    private const string BackupDirectoryName = ".update-backup";

    private static InstallHelper _instance;
    private static readonly object SyncRoot = new object();

    public static InstallHelper Instance
    {
        get
        {
            lock (SyncRoot)
            {
                if (_instance == null)
                    _instance = new InstallHelper(enforceProtectedPaths: true);
                return _instance;
            }
        }
    }

    private string _archiveFilePath;
    private FileStream _verifiedArchive;
    private string _targetFolder;
    private string _targetExecutable;
    private bool _ownsBackup;
    private bool _ownsStaging;
    private readonly bool _enforceProtectedPaths;
    private readonly Func<string, bool> _isProtectedWorkingTree;
    private readonly List<string> _skipFiles = new List<string> { "Update.exe", "catalog.cat" };

    public Action<InstallState> InstallationStateChanged;
    public Action<double> ProgressChanged;
    public Action<string> CurrentFileChanged;
    public Action<InstallError, string> ErrorOccurred;

    public InstallError FinishStatus { get; private set; } = InstallError.None;

    public InstallHelper()
        : this(enforceProtectedPaths: false)
    {
    }

    internal InstallHelper(bool enforceProtectedPaths, Func<string, bool> isProtectedWorkingTree = null)
    {
        _enforceProtectedPaths = enforceProtectedPaths;
        _isProtectedWorkingTree = isProtectedWorkingTree ??
            (enforceProtectedPaths ? PrivilegedPathTrust.IsProtectedDirectoryTree : null);
    }

    public void Init(string archiveFilePath, string targetFolder, string targetExecutable)
    {
        _archiveFilePath = archiveFilePath;
        _verifiedArchive = null;
        _targetFolder = targetFolder;
        _targetExecutable = targetExecutable;
        _ownsBackup = false;
        _ownsStaging = false;
        FinishStatus = InstallError.None;
    }

    internal void Init(UpdateLaunchRequest request, string targetExecutable)
    {
        Init(null, request.DestinationPath, targetExecutable);
        _verifiedArchive = request.Archive;
    }

    public void StartInstall()
    {
        Task.Run(() =>
        {
            try
            {
                RunWithTargetLock();
            }
            catch (Exception ex)
            {
                Log($"Unexpected top-level error: {ex}");
                FinishStatus = InstallError.UnexpectedError;
                ErrorOccurred?.Invoke(FinishStatus, ex.Message);
                InstallationStateChanged?.Invoke(InstallState.Error);
            }
        });
    }

    private void RunWithTargetLock()
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_targetFolder));
        string pathHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        using var mutex = new Mutex(false, @"Global\CDPIUI_Update_" + pathHash);
        if (!TryAcquireTargetLock(mutex))
        {
            FinishStatus = InstallError.UpdateAlreadyRunning;
            ErrorOccurred?.Invoke(FinishStatus, Strings.UpdateAlreadyRunning);
            InstallationStateChanged?.Invoke(InstallState.Error);
            return;
        }

        try
        {
            // Release the mutex on its acquiring thread after all asynchronous file work finishes.
            RunInstallAsync(ApplicationProcessCloser.StopApplication).GetAwaiter().GetResult();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static bool TryAcquireTargetLock(Mutex mutex)
    {
        try
        {
            return mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            // Ownership transferred. RunInstallAsync checks whether recovery is needed.
            return true;
        }
    }

    internal async Task RunInstallAsync(Func<bool> stopApplication)
    {
        InstallationStateChanged?.Invoke(InstallState.Prepare);
        if (!CheckWorkingPaths(inspectStaging: true))
        {
            InstallationStateChanged?.Invoke(InstallState.Error);
            return;
        }

        Log("Starting extraction process");
        if (!stopApplication())
            FinishStatus = InstallError.PermissionDenied;

        InstallationStateChanged?.Invoke(InstallState.Unpack);
        List<string> stagedFiles = FinishStatus == InstallError.None ? await StageAsync() : null;

        bool applied = false;
        if (FinishStatus == InstallError.None && stagedFiles != null)
        {
            InstallationStateChanged?.Invoke(InstallState.Copy);
            applied = ApplyStaged(stagedFiles);
        }

        if (FinishStatus is InstallError.RecoveryRequired or InstallError.UnsafeUpdatePath or InstallError.NoOldVersion)
        {
            if (FinishStatus == InstallError.NoOldVersion)
                Log("Update was not applied. Recovery files were retained after incomplete rollback.");
            InstallationStateChanged?.Invoke(InstallState.Error);
            return;
        }

        if (stagedFiles == null)
            CleanupWorkingDirectories();
        DeleteObsoleteManifest();
        if (applied)
        {
            LaunchAndExit(afterFailedUpdate: false, "Update applied successfully and application launched.");
        }
        else
        {
            Log("Update was not applied. The previous version is kept.");
            LaunchAndExit(afterFailedUpdate: true, successMessage: null);
        }
    }

    private void LaunchAndExit(bool afterFailedUpdate, string successMessage)
    {
        FinishStatus = InstallError.OK;
        bool launched = LaunchApplication(afterFailedUpdate);
        if (!launched)
        {
            // The window stays open with the error; it was closed at once and
            // the user never saw why the application did not start.
            InstallationStateChanged?.Invoke(InstallState.Error);
            return;
        }

        InstallationStateChanged?.Invoke(InstallState.Completed);
        ProgressChanged?.Invoke(1.0);
        if (successMessage != null)
            Log(successMessage);
        Application.Exit();
    }

    private string StagingFolder => Path.Combine(_targetFolder, StagingDirectoryName);
    private string BackupFolder => Path.Combine(_targetFolder, BackupDirectoryName);
    private string ApplyMarkerPath => Path.GetFullPath(Path.Combine(_targetFolder, ApplyMarkerName));
    // Files written by the last update, so files dropped from a newer version can be removed.
    // A patch holds only the files that changed since the previous build, so a file that is
    // missing from it is not a removed file. Removing such files (by a manifest of the previous
    // update) deleted files that an earlier patch had brought and this one did not change.
    private string ObsoleteManifestPath => Path.Combine(_targetFolder, ".update-manifest");

    private sealed class UnsafeUpdatePathException(string path, Exception inner = null)
        : IOException($"Cannot use the update path {path}.", inner)
    {
        public string UpdatePath { get; } = path;
    }

    private void EnsureUpdatePath(string path)
    {
        try
        {
            ArchivePaths.EnsureNoReparsePoints(_targetFolder, path);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            throw new UnsafeUpdatePathException(path, exception);
        }
    }

    private void ReportUnsafePath(UnsafeUpdatePathException exception)
    {
        FinishStatus = InstallError.UnsafeUpdatePath;
        Log(exception.ToString());
        ErrorOccurred?.Invoke(FinishStatus, string.Format(Strings.UnsafeUpdatePath, exception.UpdatePath));
    }

    private bool CheckWorkingPaths(bool inspectStaging = false, bool requireStaging = false)
    {
        try
        {
            EnsureUpdatePath(_targetFolder);
            if (!CheckApplyMarker())
                return false;

            EnsureUpdatePath(StagingFolder);
            if (requireStaging || Directory.Exists(StagingFolder))
                RequireProtectedWorkingTree(StagingFolder);
            if (inspectStaging)
                InspectWorkingDirectory(StagingFolder);
            return CheckBackup();
        }
        catch (UnsafeUpdatePathException exception)
        {
            ReportUnsafePath(exception);
            return false;
        }
    }

    private void RequireProtectedWorkingTree(string path)
    {
        if (_isProtectedWorkingTree != null && !_isProtectedWorkingTree(path))
            throw new UnsafeUpdatePathException(path);
    }

    private void RequireProtectedFile(string path)
    {
        if (_enforceProtectedPaths &&
            !PrivilegedPathTrust.IsProtectedApplicationDirectory(Path.GetDirectoryName(path), path))
        {
            throw new UnsafeUpdatePathException(path);
        }
    }

    private void PrepareWriteDirectory(string path, bool privateWork = false)
    {
        EnsureUpdatePath(path);
        if (!_enforceProtectedPaths)
        {
            Directory.CreateDirectory(path);
            return;
        }

        // Directory creation does not inherit the parent's owner. Supply the trusted owner
        // explicitly for each missing component and keep the existing protected directories.
        var missing = new Stack<string>();
        string current = path;
        while (!Directory.Exists(current))
        {
            missing.Push(current);
            current = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(current))
                throw new UnsafeUpdatePathException(path);
        }

        if (!PrivilegedPathTrust.IsProtectedApplicationDirectory(current))
            throw new UnsafeUpdatePathException(current);
        if (missing.Count == 0)
            return;

        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm(privateWork ? WorkingDirectoryDacl : TrustedOwner);
        while (missing.TryPop(out string directory))
        {
            new DirectoryInfo(directory).Create(security);
            if (!PrivilegedPathTrust.IsProtectedApplicationDirectory(directory))
                throw new UnsafeUpdatePathException(directory);
        }
    }

    private void CreateWorkingDirectory(string path)
    {
        PrepareWriteDirectory(path, privateWork: true);
        RequireProtectedWorkingTree(path);
    }

    private void PrepareBackupDirectory()
    {
        if (_ownsBackup)
            return;

        if (_enforceProtectedPaths && Directory.Exists(BackupFolder))
        {
            EnsureUpdatePath(BackupFolder);
            RequireProtectedWorkingTree(BackupFolder);
            // Recreate a verified empty directory so stale inheritable ACEs cannot reach
            // the backup's new children. A retained nonempty directory is never deleted.
            Directory.Delete(BackupFolder, recursive: false);
        }

        CreateWorkingDirectory(BackupFolder);
        _ownsBackup = true;
    }

    private bool CheckApplyMarker()
    {
        string marker = ApplyMarkerPath;
        try
        {
            if (ArchivePaths.ReadExistingAttributes(marker) is null)
                return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Cannot inspect update marker {marker}: {ex.Message}");
        }

        return ReportRecoveryRequired(marker);
    }

    private bool CheckBackup()
    {
        string backup = Path.GetFullPath(BackupFolder);
        try
        {
            FileAttributes? attributes = ArchivePaths.ReadExistingAttributes(backup);
            if (attributes is null)
                return true;

            if ((attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
            {
                RequireProtectedWorkingTree(backup);
                if (!Directory.EnumerateFileSystemEntries(backup).Any())
                    return true;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException ||
            (ex is IOException && ex is not UnsafeUpdatePathException))
        {
            Log($"Cannot inspect update backup {backup}: {ex.Message}");
        }

        return ReportRecoveryRequired(backup);
    }

    private bool ReportRecoveryRequired(string path, string markerPath = null)
    {
        FinishStatus = InstallError.RecoveryRequired;
        Log($"Update stopped with recovery files at {path}.");
        string message = string.Format(Strings.RecoveryRequired, path);
        if (markerPath != null)
        {
            Log($"The update apply marker was retained at {markerPath}.");
            message += Environment.NewLine + markerPath;
        }
        ErrorOccurred?.Invoke(FinishStatus, message);
        return false;
    }

    /// <summary>
    /// Extracts the update into the staging folder without touching the installed files.
    /// </summary>
    /// <returns>Relative paths of the staged files, or null if the update cannot be applied</returns>
    internal async Task<List<string>> StageAsync()
    {
        using FileStream verifiedArchive = _verifiedArchive;
        if (!CheckWorkingPaths())
            return null;

        try
        {
            if (verifiedArchive == null && (string.IsNullOrWhiteSpace(_archiveFilePath) || !File.Exists(_archiveFilePath)))
            {
                FinishStatus = InstallError.FileNotFound;
                return null;
            }

            using (ZipArchive zip = verifiedArchive != null
                ? new ZipArchive(verifiedArchive, ZipArchiveMode.Read, leaveOpen: true)
                : ZipFile.OpenRead(_archiveFilePath))
            {
                // The tray checked the same limits before it staged the package. The check here
                // also covers a package that reaches the tool in another way.
                ArchivePaths.EnsureWithinLimits(zip.Entries);
                var fileEntries = GetFileEntries(zip);

                int totalFiles = fileEntries.Count;
                if (totalFiles == 0)
                {
                    Log("No files found to extract in the update archive.");
                    FinishStatus = InstallError.ExtractingFile;
                    return null;
                }

                foreach (var (_, relativePath) in fileEntries)
                {
                    if (TryGetDestination(_targetFolder, relativePath, out string destination))
                        EnsureNotReservedUpdatePath(destination);
                }

                PrepareWriteDirectory(_targetFolder);
                DeleteWorkingDirectory(StagingFolder);
                CreateWorkingDirectory(StagingFolder);
                _ownsStaging = true;

                var staged = new List<string>();
                var stagedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string manifestPath = Path.GetFullPath(Path.Combine(_targetFolder, UpdatePackageLayers.ManifestFileName));
                int extracted = 0;
                foreach (var (entry, relativePath) in fileEntries)
                {
                    string destPath;
                    string stagedPath;
                    if (!TryGetDestination(_targetFolder, relativePath, out destPath) ||
                        !TryGetDestination(StagingFolder, relativePath, out stagedPath))
                    {
                        Log($"Archive entry '{entry.FullName}' points outside of the target folder. Update aborted.");
                        FinishStatus = InstallError.ExtractingFile;
                        return null;
                    }

                    var fileName = Path.GetFileName(relativePath);
                    // The catalog of a patch lists only the files of that patch. Copied into the
                    // application folder, it no longer matched the folder after the next patch.
                    bool isCatalog = string.Equals(fileName, "catalog.cat", StringComparison.OrdinalIgnoreCase);
                    bool isManifest = string.Equals(destPath, manifestPath, StringComparison.OrdinalIgnoreCase);
                    if (isCatalog || isManifest ||
                        (_skipFiles.Contains(fileName, StringComparer.OrdinalIgnoreCase) && File.Exists(destPath)))
                    {
                        Log($"Skipping {relativePath}");
                        continue;
                    }

                    CurrentFileChanged?.Invoke($"Extracting {relativePath}");
                    EnsureUpdatePath(destPath);
                    await Task.Run(() => ExtractEntry(entry, stagedPath));

                    if (stagedSet.Add(relativePath))
                        staged.Add(relativePath);
                    ProgressChanged?.Invoke((double)++extracted / totalFiles);
                }

                return staged;
            }
        }
        catch (UnsafeUpdatePathException exception)
        {
            ReportUnsafePath(exception);
            return null;
        }
        catch (UnauthorizedAccessException uaEx)
        {
            Log($"Permission denied while extracting the update: {uaEx.Message}");
            FinishStatus = InstallError.PermissionDenied;
            return null;
        }
        catch (Exception ex)
        {
            Log($"Extraction failed: {ex}");
            FinishStatus = InstallError.ExtractingFile;
            return null;
        }
    }

    private static List<(ZipArchiveEntry Entry, string RelativePath)> GetFileEntries(ZipArchive zip)
    {
        // Entries with the path relative to the installation, layer by layer: a later
        // layer overwrites the files of an earlier one.
        return GetLayerPrefixes(zip)
            .SelectMany(prefix => zip.Entries
                .Select(e => new { Entry = e, Name = e.FullName.Replace('\\', '/') })
                .Where(e => e.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !e.Name.EndsWith("/"))
                .Select(e => (e.Entry, RelativePath: e.Name.Substring(prefix.Length))))
            .ToList();
    }

    private void ExtractEntry(ZipArchiveEntry entry, string stagedPath)
    {
        EnsureUpdatePath(stagedPath);
        PrepareWriteDirectory(Path.GetDirectoryName(stagedPath), privateWork: true);
        // An entry that gives more data than its header says stops the update, as in the tray.
        if (!_enforceProtectedPaths)
        {
            ArchivePaths.ExtractToFileBounded(entry, stagedPath);
            return;
        }

        if (File.Exists(stagedPath))
        {
            RequireProtectedFile(stagedPath);
            ArchivePaths.ExtractToFileBounded(entry, stagedPath);
            return;
        }

        var security = new FileSecurity();
        security.SetSecurityDescriptorSddlForm(StagedFileDacl);
        using FileStream target = new FileInfo(stagedPath).Create(FileMode.CreateNew, FileSystemRights.Write,
            FileShare.None, 4096, FileOptions.SequentialScan, security);
        ArchivePaths.ExtractToStreamBounded(entry, target);
    }

    /// <summary>
    /// Prefixes of the archive folders to apply, in order: layers/0/, layers/1/, ... in packages
    /// made by the application, or CDPIUI/ in a single published patch.
    /// </summary>
    internal static List<string> GetLayerPrefixes(ZipArchive zip) =>
        // The tray verified the catalogs of the same layers (PackageStaging): one shared rule.
        UpdatePackageLayers.GetPrefixes(zip.Entries.Select(e => e.FullName));

    /// <summary>
    /// Moves the staged files into place. Replaced files are kept in the backup folder
    /// and moved back if any file cannot be applied.
    /// </summary>
    internal bool ApplyStaged(List<string> stagedFiles)
    {
        if (!CheckWorkingPaths(requireStaging: true))
            return false;

        UpdateApplyMarker marker = null;
        try
        {
            bool applied = ApplyStagedWithMarker(stagedFiles, ref marker);
            if (FinishStatus is InstallError.RecoveryRequired or InstallError.UnsafeUpdatePath or InstallError.NoOldVersion)
                return false;

            if (applied)
                InstallationStateChanged?.Invoke(InstallState.Finalize);

            string retainedDirectory = CleanupWorkingDirectories();
            if (retainedDirectory != null)
                return ReportRecoveryRequired(Path.GetFullPath(retainedDirectory), marker == null ? null : ApplyMarkerPath);

            // The next run needs the marker whenever cleanup does not complete.
            if (marker != null && !TryCompleteApplyMarker(marker))
                return false;

            return applied;
        }
        finally
        {
            marker?.Dispose();
        }
    }

    private bool ApplyStagedWithMarker(List<string> stagedFiles, ref UpdateApplyMarker marker)
    {
        // Relative path and whether an installed file was moved to the backup folder.
        var applied = new List<KeyValuePair<string, bool>>();
        try
        {
            foreach (string path in stagedFiles)
                GetApplyPaths(path);

            // The file apply seam also runs in the portable test host.
            if (OperatingSystem.IsWindows() && stagedFiles.Count != 0 && !TryBeginApply(out marker))
                return false;

            for (int i = 0; i < stagedFiles.Count; i++)
            {
                string relativePath = stagedFiles[i];
                CurrentFileChanged?.Invoke($"Copying {relativePath}");
                var (destPath, stagedPath, backupPath) = GetApplyPaths(relativePath);
                PrepareWriteDirectory(Path.GetDirectoryName(destPath));

                bool backedUp = false;
                bool replacing = File.Exists(destPath);
                FileSecurity destinationAccess = _enforceProtectedPaths
                    ? ReadDestinationAccess(destPath, replacing)
                    : null;
                if (replacing)
                {
                    PrepareBackupDirectory();
                    PrepareWriteDirectory(Path.GetDirectoryName(backupPath), privateWork: true);
                    File.Move(destPath, backupPath);
                    backedUp = true;
                }
                applied.Add(new KeyValuePair<string, bool>(relativePath, backedUp));

                File.Move(stagedPath, destPath);
                if (destinationAccess != null)
                {
                    // Set the DACL at its final location so Windows inherits from the
                    // installation directory. Preserve explicitly protected destination ACLs.
                    destinationAccess.SetAccessRuleProtection(destinationAccess.AreAccessRulesProtected,
                        preserveInheritance: true);
                    new FileInfo(destPath).SetAccessControl(destinationAccess);
                    RequireProtectedFile(destPath);
                }
                ProgressChanged?.Invoke((double)(i + 1) / stagedFiles.Count);
            }

            return true;
        }
        catch (Exception ex)
        {
            Log($"Failed to apply the update: {ex}");
            FinishStatus = ex is UnauthorizedAccessException ? InstallError.PermissionDenied : InstallError.ExtractingFile;

            InstallationStateChanged?.Invoke(InstallState.Copy);
            if (!Rollback(applied))
            {
                FinishStatus = InstallError.NoOldVersion;
                string detail = string.Join(Environment.NewLine, ex.Message,
                    ApplyMarkerPath, Path.GetFullPath(BackupFolder), Path.GetFullPath(StagingFolder));
                ErrorOccurred?.Invoke(FinishStatus, detail);
            }
            else if (ex is UnsafeUpdatePathException unsafePath)
                ReportUnsafePath(unsafePath);
            return false;
        }
    }

    private FileSecurity ReadDestinationAccess(string destination, bool replacing)
    {
        if (!replacing)
            return ReadInheritedFileAccess(Path.GetDirectoryName(destination));

        RequireProtectedFile(destination);
        FileSecurity access = new FileInfo(destination).GetAccessControl(AccessControlSections.Access);
        if (!access.AreAccessRulesProtected)
        {
            // A file moved here earlier can still have inherited rules from its old
            // parent. Validate the rules Windows will inherit here before publishing.
            ReadInheritedFileAccess(Path.GetDirectoryName(destination));
        }

        return access;
    }

    private FileSecurity ReadInheritedFileAccess(string directory)
    {
        string probe = Path.Combine(directory, ".cdpiui-acl-" + Guid.NewGuid().ToString("N"));
        bool ownsProbe = false;
        try
        {
            // Let Windows compute actual inheritance on an empty file. Its owner is fixed
            // when the file is opened, regardless of the updater token's default owner.
            var owner = new FileSecurity();
            owner.SetSecurityDescriptorSddlForm(TrustedOwner);
            using FileStream file = new FileInfo(probe).Create(FileMode.CreateNew,
                FileSystemRights.Write | FileSystemRights.ReadPermissions, FileShare.Read,
                4096, FileOptions.None, owner);
            ownsProbe = true;
            RequireProtectedFile(probe);
            return file.GetAccessControl();
        }
        finally
        {
            if (ownsProbe)
                File.Delete(probe);
        }
    }

    private bool TryBeginApply(out UpdateApplyMarker marker)
    {
        marker = null;
        try
        {
            EnsureUpdatePath(_targetFolder);
            marker = UpdateApplyMarker.Create(ApplyMarkerPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Cannot record update apply: {ex.Message}");
            return ReportRecoveryRequired(ApplyMarkerPath);
        }
    }

    private bool TryCompleteApplyMarker(UpdateApplyMarker marker)
    {
        try
        {
            marker.MarkComplete();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Cannot clear update apply: {ex.Message}");
            return ReportRecoveryRequired(ApplyMarkerPath);
        }
    }

    private void EnsureNotReservedUpdatePath(string destination)
    {
        string relativePath = Path.GetRelativePath(_targetFolder, destination);
        int separator = relativePath.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        string firstName = (separator < 0 ? relativePath : relativePath.Substring(0, separator)).TrimEnd(' ', '.');
        if (string.Equals(firstName, ApplyMarkerName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(firstName, StagingDirectoryName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(firstName, BackupDirectoryName, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnsafeUpdatePathException(destination);
        }
    }

    private string GetCheckedDestination(string root, string relativePath)
    {
        if (!ArchivePaths.TryGetDestination(root, relativePath, out string path))
            throw new UnsafeUpdatePathException(relativePath);
        EnsureUpdatePath(path);
        return path;
    }

    private (string Destination, string Staged, string Backup) GetApplyPaths(string relativePath)
    {
        string destination = GetCheckedDestination(_targetFolder, relativePath);
        EnsureNotReservedUpdatePath(destination);
        return (destination, GetCheckedDestination(StagingFolder, relativePath),
            GetCheckedDestination(BackupFolder, relativePath));
    }

    private bool Rollback(List<KeyValuePair<string, bool>> applied)
    {
        bool restored = true;
        for (int i = applied.Count - 1; i >= 0; i--)
        {
            string relativePath = applied[i].Key;
            try
            {
                string destPath = GetCheckedDestination(_targetFolder, relativePath);
                if (applied[i].Value)
                {
                    string backupPath = GetCheckedDestination(BackupFolder, relativePath);
                    RequireProtectedFile(backupPath);
                    File.Move(backupPath, destPath, overwrite: true);
                }
                else if (File.Exists(destPath))
                    File.Delete(destPath);
                CurrentFileChanged?.Invoke($"Restored {relativePath}");
            }
            catch (Exception ex)
            {
                Log($"Failed to restore {relativePath}: {ex}");
                restored = false;
            }
        }

        Log(restored ? "Previous version restored." : "Previous version was restored only partially.");
        return restored;
    }

    private string CleanupWorkingDirectories()
    {
        // Keep the backup for manual recovery if staging cleanup fails.
        if (_ownsStaging && !TryDeleteDirectory(StagingFolder))
            return StagingFolder;
        if (_ownsBackup && !TryDeleteDirectory(BackupFolder))
            return BackupFolder;
        return null;
    }

    private void DeleteObsoleteManifest()
    {
        try
        {
            EnsureUpdatePath(ObsoleteManifestPath);
            if (File.Exists(ObsoleteManifestPath))
                File.Delete(ObsoleteManifestPath);
        }
        catch (Exception ex)
        {
            Log($"Cannot delete the old update manifest: {ex.Message}");
        }
    }

    private bool TryDeleteDirectory(string path)
    {
        try
        {
            DeleteWorkingDirectory(path);
            return true;
        }
        catch (Exception ex)
        {
            Log($"Failed to delete {path}: {ex.Message}");
            return false;
        }
    }

    private void DeleteWorkingDirectory(string path)
    {
        EnsureUpdatePath(path);
        if (Directory.Exists(path))
            RequireProtectedWorkingTree(path);
        if (InspectWorkingDirectory(path))
            Directory.Delete(path, true);
    }

    private static bool InspectWorkingDirectory(string path)
    {
        try
        {
            if (ArchivePaths.ReadExistingAttributes(path) is not FileAttributes rootAttributes)
                return false;
            if ((rootAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new UnsafeUpdatePathException(path);

            var pending = new Stack<string>();
            pending.Push(path);
            while (pending.TryPop(out string directory))
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    FileAttributes attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new UnsafeUpdatePathException(entry);
                    if ((attributes & FileAttributes.Directory) != 0)
                        pending.Push(entry);
                }
            }
            return true;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException ||
            (exception is IOException && exception is not UnsafeUpdatePathException))
        {
            throw new UnsafeUpdatePathException(path, exception);
        }
    }

    private bool LaunchApplication(bool error = false)
    {
        try
        {
            string exePath = Path.Combine(_targetFolder, _targetExecutable);
            if (!File.Exists(exePath))
            {
                FinishStatus = InstallError.FileNotFound;
                ErrorOccurred?.Invoke(FinishStatus, $"{exePath} not found");
                return false;
            }
            if (_enforceProtectedPaths && !PrivilegedPathTrust.IsProtectedApplicationDirectory(
                _targetFolder, Environment.ProcessPath, exePath))
            {
                FinishStatus = InstallError.UnsafeUpdatePath;
                ErrorOccurred?.Invoke(FinishStatus, string.Format(Strings.UnsafeUpdatePath, exePath));
                return false;
            }

            string param = error ? "--after-failed-update" : "--after-patching";

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = param,
                UseShellExecute = true,
                CreateNoWindow = true,
                WorkingDirectory = _targetFolder
            };

            // The updater does not wait for the application, so only the handle is released.
            using (Process.Start(psi))
            { }
            FinishStatus = InstallError.OK;
            CurrentFileChanged?.Invoke($"Launching {_targetExecutable} {param}");
            Log($"Launching {_targetExecutable} with {param} parameter");
            return true;
        }
        catch (Exception ex)
        {
            Log($"Failed to launch application: {ex}");
            FinishStatus = InstallError.LaunchingApp;
            ErrorOccurred?.Invoke(FinishStatus, ex.Message);
            return false;
        }
    }

    internal static bool TryGetDestination(string root, string relativePath, out string destination)
    {
        bool valid = ArchivePaths.TryGetDestination(root, relativePath, out string resolved);
        destination = valid ? resolved : null;
        return valid;
    }

    private static void Log(string text) => UpdateLog.Write(text);
}
