using CDPIUI.Core.Store.Queue;
using CDPIUI.Core.System;

namespace CDPIUI.Core.Store;

/// <summary>Owns the selected package until the user confirms it or closes the preview.</summary>
public sealed class LocalPackPreview : IDisposable
{
    private QueueItemModel? _pending;

    internal LocalPackPreview(LocalItemInitModel item, string extractedFolder, VerifiedArchiveSnapshot? verifiedPack)
    {
        if (!StoreItemIds.IsOrdinaryItem(item.StoreId))
            throw new InvalidDataException("StoreId is not allowed for a local pack.");

        Item = item;
        OperationId = Guid.NewGuid().ToString();
        _pending = new QueueItemModel(item.StoreId!, OperationId, packFilePath: verifiedPack == null ? extractedFolder : null)
        {
            VerifiedPack = verifiedPack,
            OwnsPreviewFolder = verifiedPack == null,
        };
    }

    public LocalItemInitModel Item { get; }
    public string OperationId { get; }

    internal bool TryEnqueue(QueueManagerService queue, CancellationToken cancellationToken)
    {
        QueueItemModel? request = Interlocked.Exchange(ref _pending, null);
        if (request == null)
            return false;
        if (cancellationToken.IsCancellationRequested)
        {
            request.ReleasePendingPack();
            return false;
        }

        // The queue takes ownership on entry, including when it refuses a duplicate.
        return queue.TryEnqueue(request);
    }

    public void Dispose() => Interlocked.Exchange(ref _pending, null)?.ReleasePendingPack();
}
