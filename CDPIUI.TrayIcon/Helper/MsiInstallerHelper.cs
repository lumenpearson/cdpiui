using CDPIUI.Shared.Pipe.Models;
using CDPIUI.TrayIcon.Helper.Basic;

namespace CDPIUI.TrayIcon.Helper;

public class MsiInstallerHelper
{
    public enum MsiState
    {
        GettingReady,
        Installing,
        Complete,
        CompleteRestartRequest,
        ExceptionHappens
    }

    private static MsiInstallerHelper? _instance;
    private static readonly object SyncRoot = new object();

    public static MsiInstallerHelper Instance
    {
        get
        {
            lock (SyncRoot)
            {
                if (_instance == null)
                    _instance = new MsiInstallerHelper();
                return _instance;
            }
        }
    }

    private MsiInstallerHelper() { }

    private class QueueItem
    {
        public string OperationId { get; init; } = "";
        public string FilePath { get; init; } = "";
        public StoreInstallerOperation Installer { get; } = new();
    }

    private readonly Queue<QueueItem> _queue = new Queue<QueueItem>();
    private readonly HashSet<string> _pendingOps = new HashSet<string>();

    private QueueItem? _current;

    public void AddToQueue(string operationId, string fileName)
    {
        lock (SyncRoot)
        {
            if (_pendingOps.Contains(operationId) || _current?.OperationId == operationId)
                return;

            var item = new QueueItem
            {
                OperationId = operationId,
                FilePath = fileName
            };

            _queue.Enqueue(item);
            _pendingOps.Add(operationId);
        }

        _ = PipeHelper
            .SendMsiInstallationPacket(MSIInstallationMessageIds.SetOperationStatus, operationId, MsiState.GettingReady);

        TryStartNext();
    }

    public void RemoveFromQueue(string operationId)
    {
        bool removedFromWaiting = false;

        lock (SyncRoot)
        {
            if (_current?.OperationId == operationId)
            {
                try
                {
                    _current.Installer.Cancel();
                }
                catch (Exception ex)
                {
                    Logger.Instance?.CreateErrorLog(
                        nameof(MsiInstallerHelper), $"Failed to kill process for {operationId}: {ex.Message}");
                }
            }
            else if (_pendingOps.Contains(operationId))
            {
                var newQ = new Queue<QueueItem>(_queue.Count);
                while (_queue.Count > 0)
                {
                    var item = _queue.Dequeue();
                    if (item.OperationId == operationId)
                    {
                        removedFromWaiting = true;
                        continue;
                    }
                    newQ.Enqueue(item);
                }
                while (newQ.Count > 0)
                    _queue.Enqueue(newQ.Dequeue());

                _pendingOps.Remove(operationId);
            }
        }

        if (removedFromWaiting)
        {
            _ = PipeHelper
                .SendMsiInstallationPacket(MSIInstallationMessageIds.RemoveOperationId, operationId);
        }

        TryStartNext();
    }

    private void TryStartNext()
    {
        QueueItem next;
        lock (SyncRoot)
        {
            if (_current != null || _queue.Count == 0)
                return;

            next = _queue.Dequeue();
            _pendingOps.Remove(next.OperationId);
            _current = next;
        }

        // The pipe reader cannot receive cancellation while synchronous staging or WinTrust runs.
        // Claim the queue slot first, then let the reader process the next message.
        _ = Task.Run(() => ProcessMsi(next));
    }

    private async Task ProcessMsi(QueueItem item)
    {
        string operationId = item.OperationId;
        string filePath = item.FilePath;
        try
        {
            string sourcePath = Path.GetFullPath(filePath);
            if (!TrustedPaths.IsAllowed(sourcePath, "package installation"))
                throw new UnauthorizedAccessException("The package is outside the application directories.");

            StoreInstallerPublisherPolicy? policy = StoreInstallerPublisherPolicy.FindPolicy(sourcePath, TrustedPaths.AllowedRoots);
            StoreInstallerResult result = await item.Installer.RunAsync(sourcePath, policy,
                () => _ = PipeHelper.SendMsiInstallationPacket(
                    MSIInstallationMessageIds.SetOperationStatus, operationId, MsiState.Installing)).ConfigureAwait(false);
            if (result.Verification != StoreInstallerVerification.Approved)
            {
                RejectPackage(operationId, result.Verification);
                return;
            }

            int? exitCode = result.ExitCode;
            if (exitCode == 3010 || exitCode == 1641)
            {
                _ = PipeHelper.SendMsiInstallationPacket(MSIInstallationMessageIds.SetOperationStatus, operationId, MsiState.CompleteRestartRequest);
            }
            else if (exitCode == 0 || exitCode == 1638)
            {
                _ = PipeHelper.SendMsiInstallationPacket(MSIInstallationMessageIds.SetOperationStatus, operationId, MsiState.Complete);
            }
            else
            {
                _ = PipeHelper.SendMsiInstallationPacket(MSIInstallationMessageIds.SetOperationStatus, operationId, MsiState.ExceptionHappens);
                Logger.Instance.CreateErrorLog(nameof(MsiInstallerHelper), $"Cannot install package {exitCode}");

                NotifyHelper.ShowMessage(
                    LocaleHelper.GetLocaleString("MsiInstallerHelper"),
                    string.Format(LocaleHelper.GetLocaleString("MsiInstallerHelperErr"), Path.GetFileNameWithoutExtension(filePath), exitCode),
                    "LOGGER:OPEN_MSI_LOG"
                );
            }
        }
        catch (OperationCanceledException)
        {
            _ = PipeHelper.SendMsiInstallationPacket(MSIInstallationMessageIds.SetOperationStatus, operationId, MsiState.ExceptionHappens);
            Logger.Instance.CreateWarningLog(nameof(MsiInstallerHelper), $"Installation for {operationId} was cancelled.");
        }
        catch (Exception ex)
        {
            _ = PipeHelper.SendMsiInstallationPacket(MSIInstallationMessageIds.SetOperationStatus, operationId, MsiState.ExceptionHappens);
            Logger.Instance.CreateErrorLog(nameof(MsiInstallerHelper), $"Exception while installing {filePath}: {ex}");

            NotifyHelper.ShowMessage(
                    LocaleHelper.GetLocaleString("MsiInstallerHelper"),
                    string.Format(LocaleHelper.GetLocaleString("MsiInstallerHelperErr"), Path.GetFileNameWithoutExtension(filePath), "ERR_UNKNOWN"),
                    "LOGGER:OPEN_MSI_LOG"
                );
        }
        finally
        {
            lock (SyncRoot)
                _current = null;

            TryStartNext();
        }
    }

    private static void RejectPackage(string operationId, StoreInstallerVerification verification)
    {
        _ = PipeHelper.SendMsiInstallationPacket(MSIInstallationMessageIds.SetOperationStatus, operationId, MsiState.ExceptionHappens);
        Logger.Instance.CreateWarningLog(nameof(MsiInstallerHelper), $"Store installer rejected: {verification}.");
        NotifyHelper.ShowMessage(LocaleHelper.GetLocaleString("MsiInstallerHelper"),
            LocaleHelper.GetLocaleString(RefusalMessageKey(verification)), "LOGGER:OPEN_MSI_LOG");
    }

    internal static string RefusalMessageKey(StoreInstallerVerification verification) => verification switch
    {
        StoreInstallerVerification.NoPolicy => "StoreInstallerNoPublisherPolicy",
        StoreInstallerVerification.FileMismatch => "StoreInstallerUnexpectedFile",
        StoreInstallerVerification.PublisherMismatch => "StoreInstallerUnexpectedPublisher",
        _ => "StoreInstallerSignatureUnavailable",
    };
}
