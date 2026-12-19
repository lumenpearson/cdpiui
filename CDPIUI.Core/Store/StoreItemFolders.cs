using CDPIUI.Core.Basic;
using CDPIUI.Core.Data;
using CDPIUI.Core.Store.Database;
using CDPIUI.Core.Store.Queue;
using CDPIUI.Core.Store.ViewModels;
using CDPIUI.Core.System;
using CDPIUI.Shared;
using CDPIUI.Shared.Models;
using CDPIUI.Shared.PrettyErrorConversionService;

namespace CDPIUI.Core.Store;

/// <summary>
/// File operations on the folders of installed Store items.
/// </summary>
internal static class StoreItemFolders
{
    /// <summary>
    /// Deletes the folder of an item, retrying while its files are still in use.
    /// </summary>
    public static async Task DeleteItemDirectoryAsync(string directory)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException) when (!Path.Exists(directory))
            {
                return;
            }
            catch (Exception error) when (attempt < 5 && error is (IOException or UnauthorizedAccessException))
            {
                await Task.Delay(500 * attempt);
            }
        }
    }

    /// <summary>
    /// RemoveItemAsync works from the database record, which a failed first installation does
    /// not have yet; its downloaded files stayed in the item folder.
    /// </summary>
    public static void DeleteFolderWithoutRecord(string itemId)
    {
        if (!StoreItemIds.IsValid(itemId) ||
            itemId == SharedConstants.ApplicationStoreId ||
            itemId == SharedConstants.LocalUserItemsId ||
            DatabaseHelper.Instance.GetItemById(itemId) != null)
            return;

        string itemFolder = Path.Combine(Directories.StoreItemsDirectory, itemId);
        if (!Directory.Exists(itemFolder) || !StoreItemIds.IsItemFolder(itemFolder))
            return;
        try
        {
            Directory.Delete(itemFolder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Instance.CreateWarningLog(nameof(StoreHelper), $"Cannot delete \"{itemFolder}\": {ex.Message}");
        }
    }

    // A local pack names its icon as $DYNAMICIMAGE(icon.png) relative to the pack. Evaluated later
    // without the pack folder, the path pointed into the repository cache, so the icon of a local
    // pack is stored as a full path, and only when the file is inside the item folder.
    public static string? GetIconPath(RepoItemModel item, string itemFolder)
    {
        const string prefix = "$DYNAMICIMAGE(";
        string? icon = item.icon;
        if (item.filetype != "localPack" || icon == null ||
            !icon.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !icon.EndsWith(')'))
            return icon;

        try
        {
            string root = Path.GetFullPath(itemFolder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string path = Path.GetFullPath(Path.Combine(itemFolder, icon[prefix.Length..^1]));
            return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(path) ? path : icon;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return icon;
        }
    }

    public static OperationResultModel<EmptyResult> CreateItemDirectory(string itemId, string itemFolder, bool clean)
    {
        if (itemId == SharedConstants.ApplicationStoreId || itemId == SharedConstants.LocalUserItemsId)
            clean = false;

        try
        {
            if (Path.Exists(itemFolder) && !string.Equals(itemFolder, Directories.DataDirectory, StringComparison.OrdinalIgnoreCase))
            {
                if (clean)
                    Directory.Delete(itemFolder, recursive: true);
            }
            Directory.CreateDirectory(itemFolder);
        }
        catch (Exception ex)
        {
            return OperationResultModel<EmptyResult>
                .FailureResult(ErrorModel.OnlyErrorCode(StoreInstallErrors.FromException(ex)));
        }

        return OperationResultModel<EmptyResult>
            .SuccessResult();
    }

    public static OperationResultModel<EmptyResult> CopyLocalPack(string itemId, string itemFolder, string packFilePath,
        LocalPackPublication publication, CancellationToken cancellationToken)
    {
        try
        {
            if (itemId != SharedConstants.ApplicationStoreId)
            {
                // The reader validates metadata before publication. Check that the manifest still exists.
                if (!File.Exists(Path.Combine(packFilePath, "init.json")))
                    return OperationResultModel<EmptyResult>
                        .FailureResult(StoreInstallErrors.FromCode(PrettyErrorCode.PACK_NOT_SUPPORTED_TYPE));

                Directory.CreateDirectory(Path.GetDirectoryName(itemFolder)!);
                if (!publication.TryPromote(itemFolder, packFilePath, cancellationToken))
                    return OperationResultModel<EmptyResult>.UnSuccessResult();
            }
            else
            {
                File.Copy(packFilePath, Path.Combine(itemFolder, "patch.cdpipatch"), overwrite: true);
            }
        }
        catch (Exception ex)
        {
            return OperationResultModel<EmptyResult>
                .FailureResult(ErrorModel.OnlyErrorCode(StoreInstallErrors.FromException(ex)));
        }

        return OperationResultModel<EmptyResult>
            .SuccessResult();
    }

    public static OperationResultModel<EmptyResult> CopyVerifiedLocalPack(
        string itemId,
        string itemFolder,
        VerifiedArchiveSnapshot verifiedPack,
        LocalPackPublication publication,
        CancellationToken cancellationToken)
    {
        string? incoming = $"{itemFolder}.incoming-{Guid.NewGuid():N}";
        try
        {
            if (itemId == SharedConstants.ApplicationStoreId)
                throw new InvalidDataException("An application update cannot use a local pack snapshot.");

            verifiedPack.ExtractTo(incoming);
            if (!File.Exists(Path.Combine(incoming, "init.json")))
                return OperationResultModel<EmptyResult>
                    .FailureResult(StoreInstallErrors.FromCode(PrettyErrorCode.PACK_NOT_SUPPORTED_TYPE));

            // Confirm the candidate before changing the canonical item, then check it again after promotion.
            using (verifiedPack.HoldMatchingTree(incoming))
            {
                // Windows requires closing descendant handles before renaming their parent directory.
            }
            if (!publication.TryPromote(itemFolder, incoming, cancellationToken))
                return OperationResultModel<EmptyResult>.UnSuccessResult();
            incoming = null;

            using var published = verifiedPack.HoldMatchingTree(itemFolder);
        }
        catch (Exception ex)
        {
            return OperationResultModel<EmptyResult>
                .FailureResult(ErrorModel.OnlyErrorCode(StoreInstallErrors.FromException(ex)));
        }
        finally
        {
            if (incoming != null && Directory.Exists(incoming))
            {
                try
                {
                    Directory.Delete(incoming, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.Instance.CreateWarningLog(nameof(StoreHelper), $"Cannot delete verified pack staging folder \"{incoming}\": {ex.Message}");
                }
            }
        }

        return OperationResultModel<EmptyResult>
            .SuccessResult();
    }

    // Keep the old folder until the database accepts the new item. A failed after-action
    // must not restore stale files over a row that was already committed.
    internal sealed class LocalPackPublication(QueueItemModel request) : IDisposable
    {
        private string? _itemFolder;
        private string? _previous;

        internal bool TryPromote(string itemFolder, string incoming, CancellationToken token)
        {
            if (!request.TryBeginLocalPublication(token))
                return false;
            _previous = MoveItemFolderIntoPlace(itemFolder, incoming);
            _itemFolder = itemFolder;
            // The old staging name is no longer ours, even if another directory appears there.
            request.OwnsPreviewFolder = false;
            return true;
        }

        internal void Commit()
        {
            _itemFolder = null;
            DeletePreviousItemFolder(_previous);
            _previous = null;
        }

        public void Dispose()
        {
            if (_itemFolder == null)
                return;
            RetainRejectedPublication(_itemFolder, _previous);
            _itemFolder = null;
        }
    }

    // The previous version is restored when the new folder cannot be moved in.
    internal static string? MoveItemFolderIntoPlace(string itemFolder, string packFilePath)
    {
        string? previous = null;
        if (Directory.Exists(itemFolder))
        {
            previous = $"{itemFolder}.previous-{Guid.NewGuid():N}";
            Directory.Move(itemFolder, previous);
        }
        try
        {
            Directory.Move(packFilePath, itemFolder);
        }
        catch
        {
            if (previous != null)
            {
                try
                {
                    Directory.Move(previous, itemFolder);
                }
                catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException)
                {
                    Logger.Instance.CreateWarningLog(nameof(StoreHelper),
                        $"Cannot restore '{itemFolder}'. The previous item remains at '{previous}'. {restoreError.Message}");
                }
            }
            throw;
        }

        return previous;
    }

    private static void DeletePreviousItemFolder(string? previous)
    {
        if (previous != null)
        {
            try
            { Directory.Delete(previous, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Instance.CreateWarningLog(nameof(StoreHelper), $"Cannot delete the previous version \"{previous}\": {ex.Message}");
            }
        }
    }

    private static void RetainRejectedPublication(string itemFolder, string? previous)
    {
        string rejected = $"{itemFolder}.unverified-{Guid.NewGuid():N}";
        try
        {
            // Preserve the rejected tree for diagnosis. Its contents no longer have verified provenance.
            if (Directory.Exists(itemFolder))
            {
                Directory.Move(itemFolder, rejected);
                Logger.Instance.CreateWarningLog(nameof(StoreHelper), $"Retained an unregistered Store item at '{rejected}'.");
            }
            if (previous != null)
                Directory.Move(previous, itemFolder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Logger.Instance.CreateWarningLog(nameof(StoreHelper),
                $"Cannot restore Store item '{itemFolder}'. Previous folder: '{previous}'. {exception.Message}");
        }
    }
}
