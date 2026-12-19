using CDPIUI.Core.System;

namespace CDPIUI.Core.Store.Queue;

public class QueueItemModel(string itemId, string operationId, string? version = null, bool cleanDirectoryBeforeInstalling = false, string? packFilePath = null)
{
    public string OperationId { get; } = operationId;
    public string ItemId { get; } = itemId;
    public string Version { get; } = version ?? string.Empty;
    public bool CleanDirectoryBeforeInstalling { get; } = cleanDirectoryBeforeInstalling;
    public string? PackFilePath { get; } = packFilePath ?? string.Empty;
    // The handle, not a Boolean, is the signed-pack authority used by the final reader.
    internal VerifiedArchiveSnapshot? VerifiedPack { get; init; }
    internal bool HasLocalPack => VerifiedPack != null || !string.IsNullOrEmpty(PackFilePath);
    internal bool OwnsPreviewFolder { get; set; }

    private readonly object _operationLock = new();
    private bool _canCancel = true;
    private bool _cancelling;
    private bool _finished;
    internal CancellationTokenSource OperationSource { get; private set; } = null!;

    internal bool TryStartWork()
    {
        lock (_operationLock)
        {
            if (!_canCancel)
                return false;
            OperationSource = new CancellationTokenSource();
            return true;
        }
    }

    internal bool TryCancel()
    {
        lock (_operationLock)
        {
            if (!_canCancel)
                return false;
            _canCancel = false;
            _cancelling = true;
            Status = DownloadStage = "CANC";
        }

        try
        {
            // A callback can complete this item and start another operation on the same thread.
            OperationSource?.Cancel();
            return true;
        }
        finally
        {
            lock (_operationLock)
            {
                _cancelling = false;
                if (_finished)
                    OperationSource?.Dispose();
            }
        }
    }

    internal bool TryBeginLocalPublication(CancellationToken token)
    {
        lock (_operationLock)
        {
            if (!_canCancel || token.IsCancellationRequested)
                return false;
            // Finish registration or restore the previous folder once promotion starts.
            _canCancel = false;
            return true;
        }
    }

    internal void CompleteWork()
    {
        lock (_operationLock)
        {
            _finished = true;
            _canCancel = false;
            if (!_cancelling)
                OperationSource?.Dispose();
        }
        ReleasePendingPack();
    }

    internal void ReleasePendingPack()
    {
        VerifiedPack?.Dispose();
        if (OwnsPreviewFolder && !string.IsNullOrEmpty(PackFilePath))
        {
            OwnsPreviewFolder = false;
            LocalItemsInstallerHelper.TryDeleteDirectory(PackFilePath);
        }
    }

    public string Status { get; set; } = "WAIT";
    public string DownloadStage { get; set; } = string.Empty;
    public double DownloadProgress { get; set; }
    public string ErrorCode { get; set; } = string.Empty;
}
