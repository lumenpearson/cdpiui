using System.Security.AccessControl;
using System.Text.Json;
using CDPIUI.Shared.Basic.Filesystem;
using CDPIUI.Shared.ConditionalLaunch;
using CDPIUI.Shared.Security;
using CDPIUI.TrayIcon.Helper;
using CDPIUI.TrayIcon.Helper.Basic;

namespace CDPIUI.TrayIcon.ConditionalLaunch;

/// <summary>Persists consent in the protected installation and keeps it separate from task files.</summary>
internal sealed class ConditionalServiceApprovalStore
{
    private const int MaximumRecords = 1024;
    private const int MaximumFileBytes = 256 * 1024;
    private const string DirectorySecurityDescriptor = "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";
    private const string FileSecurityDescriptor = "O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)";
    private readonly object _sync = new();

    public bool Contains(ConditionalServiceApproval approval)
    {
        lock (_sync)
            return TryRead(out var records, out _) && records.Contains(approval);
    }

    public bool Save(ConditionalServiceApproval approval)
    {
        lock (_sync)
        {
            if (!TryRead(out var records, out string path))
                return false;
            records.RemoveAll(record => record.DesktopUserSid == approval.DesktopUserSid && record.TaskId == approval.TaskId);
            records.Add(approval);
            return TryWrite(path, records);
        }
    }

    public bool Reconcile(string? desktopUserSid, IReadOnlyList<ConditionalTask> tasks)
    {
        if (desktopUserSid == null)
            return false;

        lock (_sync)
        {
            if (!TryRead(out var records, out string path))
                return false;
            if (records.Count == 0)
                return true;

            int removed = RemoveStaleApprovals(records, desktopUserSid, tasks);
            return removed == 0 || TryWrite(path, records);
        }
    }

    internal static int RemoveStaleApprovals(
        List<ConditionalServiceApproval> records, string desktopUserSid, IReadOnlyList<ConditionalTask> tasks)
    {
        var current = tasks.GroupBy(task => Guid.Parse(task.Id))
            .Where(sameId => sameId.Count() == 1)
            .Select(sameId => ConditionalServiceConsent.CreateApproval(desktopUserSid, sameId.Single()))
            .OfType<ConditionalServiceApproval>()
            .ToHashSet();
        return records.RemoveAll(record => record.DesktopUserSid == desktopUserSid && !current.Contains(record));
    }

    private static bool TryRead(out List<ConditionalServiceApproval> records, out string path)
    {
        records = [];
        path = string.Empty;
        try
        {
            string root = Utils.GetDataDirectory();
            if (string.IsNullOrEmpty(root))
                return false;
            string trayExecutable = Path.Combine(root, "CDPIUI_TrayIcon.exe");
            if (!string.Equals(Environment.ProcessPath, trayExecutable, StringComparison.OrdinalIgnoreCase) ||
                !PrivilegedPathTrust.IsProtectedApplicationDirectory(root, trayExecutable, PipeAccessPolicy.ExpectedClientPath))
                return false;

            string directory = Path.Combine(root, ".trust");
            path = Path.Combine(directory, "conditional-services.json");
            ArchivePaths.EnsureNoReparsePoints(root, path);
            if (!Directory.Exists(directory))
                return !File.Exists(directory);
            if (!PrivilegedPathTrust.IsProtectedApplicationDirectory(directory))
                return false;
            if (!File.Exists(path))
                return !Directory.Exists(path);
            if (!PrivilegedPathTrust.IsProtectedApplicationDirectory(directory, path))
                return false;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaximumFileBytes)
                return false;
            var read = JsonSerializer.Deserialize<List<ConditionalServiceApproval>>(stream);
            if (read == null || read.Count > MaximumRecords ||
                read.Any(record => record == null || string.IsNullOrEmpty(record.DesktopUserSid) ||
                    record.Fingerprint?.Length != 64 || !record.Fingerprint.All(Uri.IsHexDigit)) ||
                read.Select(record => (record.DesktopUserSid, record.TaskId)).Distinct().Count() != read.Count)
            {
                return false;
            }

            records = read;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidDataException or JsonException)
        {
            return false;
        }
    }

    private static bool TryWrite(string path, List<ConditionalServiceApproval> records)
    {
        if (records.Count > MaximumRecords)
            return false;

        byte[] content = JsonSerializer.SerializeToUtf8Bytes(records);
        if (content.Length > MaximumFileBytes)
            return false;

        string directory = Path.GetDirectoryName(path)!;
        string temporary = Path.Combine(directory, $"conditional-services-{Guid.NewGuid():N}.tmp");
        bool ownsTemporary = false;
        try
        {
            if (!Directory.Exists(directory))
            {
                var security = new DirectorySecurity();
                security.SetSecurityDescriptorSddlForm(DirectorySecurityDescriptor);
                new DirectoryInfo(directory).Create(security);
            }
            if (!PrivilegedPathTrust.IsProtectedApplicationDirectory(directory))
                return false;

            var fileSecurity = new FileSecurity();
            fileSecurity.SetSecurityDescriptorSddlForm(FileSecurityDescriptor);
            using (var stream = new FileInfo(temporary).Create(FileMode.CreateNew, FileSystemRights.FullControl,
                FileShare.None, 4096, FileOptions.None, fileSecurity))
            {
                ownsTemporary = true;
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            if (!PrivilegedPathTrust.IsProtectedApplicationDirectory(directory, temporary))
                return false;

            File.Move(temporary, path, overwrite: true);
            ownsTemporary = false;
            return PrivilegedPathTrust.IsProtectedApplicationDirectory(directory, path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            if (ownsTemporary)
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Logger.Instance.CreateWarningLog(nameof(ConditionalServiceApprovalStore),
                        "Could not remove the temporary conditional service approval file.");
                }
            }
        }
    }
}
