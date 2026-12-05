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
    public string Status { get; set; } = "WAIT";
    public string DownloadStage { get; set; } = string.Empty;
    public double DownloadProgress { get; set; }
    public string ErrorCode { get; set; } = string.Empty;
}
