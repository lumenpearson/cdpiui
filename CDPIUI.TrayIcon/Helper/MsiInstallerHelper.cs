using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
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
    }

    private readonly Queue<QueueItem> _queue = new Queue<QueueItem>();
    private readonly HashSet<string> _pendingOps = new HashSet<string>();

    private string? _currentOperationId;
    private Process? _currentProcess;

    public void AddToQueue(string operationId, string fileName)
    {
        lock (SyncRoot)
        {
            if (_pendingOps.Contains(operationId) || _currentOperationId == operationId)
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
        bool wasRunning = false;

        lock (SyncRoot)
        {
            if (_currentOperationId == operationId)
            {
                wasRunning = true;
                try
                {
                    _currentProcess?.Kill(entireProcessTree: true);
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

        if (wasRunning)
        {
            _ = PipeHelper
                .SendMsiInstallationPacket(MSIInstallationMessageIds.SetOperationStatus, operationId, MsiState.ExceptionHappens);
            Logger.Instance?.CreateErrorLog(nameof(MsiInstallerHelper), $"Installation for {operationId} was cancelled by RemoveFromQueue.");
        }

        TryStartNext();
    }

    private void TryStartNext()
    {
        QueueItem? next = null;

        lock (SyncRoot)
        {
            if (_currentOperationId != null)
                return;

            if (_queue.Count == 0)
                return;

            next = _queue.Dequeue();
            if (next != null)
                _pendingOps.Remove(next.OperationId);

            if (next != null)
                _currentOperationId = next.OperationId;
        }

        if (next != null)
        {
            _ = ProcessMsi(next.OperationId, next.FilePath);
        }
    }


    private async Task ProcessMsi(string operationId, string filePath)
    {
        string? stagedPath = null;
        try
        {
            string sourcePath = Path.GetFullPath(filePath);
            if (!TrustedPaths.IsAllowed(sourcePath, "package installation"))
                throw new UnauthorizedAccessException("The package is outside the application directories.");

            StoreInstallerPublisherPolicy? policy = StoreInstallerPublisherPolicy.FindPolicy(sourcePath, TrustedPaths.AllowedRoots);
            if (policy == null)
            {
                RejectPackage(operationId, StoreInstallerVerification.NoPolicy);
                return;
            }

            // Check the held copy that the installer process will read.
            stagedPath = PackageStaging.Stage(sourcePath);
            using FileStream stagedPackage = PackageStaging.OpenForInstallerRead(stagedPath);
            StoreInstallerVerification verification = policy.Verify(stagedPackage,
                () => PackageStaging.GetVerifiedInstallerSignerSha256(stagedPackage));
            if (verification != StoreInstallerVerification.Approved)
            {
                RejectPackage(operationId, verification);
                return;
            }

            _ = PipeHelper
                .SendMsiInstallationPacket(MSIInstallationMessageIds.SetOperationStatus, operationId, MsiState.Installing);

            lock (SyncRoot)
            {
                if (string.Equals(Path.GetExtension(stagedPath), ".msi", StringComparison.OrdinalIgnoreCase))
                    _currentProcess = RunHelper.Run(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), $"/i \"{stagedPath}\" /passive /norestart");
                else
                    _currentProcess = RunHelper.Run(stagedPath, $"/install /passive /norestart");
            }

            if (_currentProcess == null)
            {
                _ = PipeHelper.SendMsiInstallationPacket(MSIInstallationMessageIds.SetOperationStatus, operationId, MsiState.ExceptionHappens);
                Logger.Instance.CreateErrorLog(nameof(MsiInstallerHelper), "The installer process did not start.");
                throw new InvalidOperationException("The installer process did not start.");
            }

            await _currentProcess.WaitForExitAsync().ConfigureAwait(false);
            int exitCode = _currentProcess.ExitCode;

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
            {
                try
                { _currentProcess?.Dispose(); }
                catch (Exception ex)
                {
                    Logger.Instance.CreateWarningLog(nameof(MsiInstallerHelper), $"Cannot release the installer process: {ex.Message}");
                }
                _currentProcess = null;
                _currentOperationId = null;
            }
            if (stagedPath != null)
                PackageStaging.Release(stagedPath);

            TryStartNext();
        }
    }

    private static void RejectPackage(string operationId, StoreInstallerVerification verification)
    {
        _ = PipeHelper.SendMsiInstallationPacket(MSIInstallationMessageIds.SetOperationStatus, operationId, MsiState.ExceptionHappens);
        Logger.Instance.CreateWarningLog(nameof(MsiInstallerHelper), $"Store installer rejected: {verification}.");
        string message = verification switch
        {
            StoreInstallerVerification.NoPolicy => "StoreInstallerNoPublisherPolicy",
            StoreInstallerVerification.FileMismatch => "StoreInstallerUnexpectedFile",
            StoreInstallerVerification.PublisherMismatch => "StoreInstallerUnexpectedPublisher",
            _ => "StoreInstallerSignatureUnavailable",
        };
        NotifyHelper.ShowMessage(LocaleHelper.GetLocaleString("MsiInstallerHelper"),
            LocaleHelper.GetLocaleString(message), "LOGGER:OPEN_MSI_LOG");
    }
}
