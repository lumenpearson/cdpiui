using CDPIUI.Core.Basic;
using CDPIUI.Core.Communication;
using CDPIUI.Core.ComponentServices;
using CDPIUI.Core.Data;
using CDPIUI.Core.Store.Database;
using CDPIUI.Core.Store.Network;
using CDPIUI.Core.Store.Queue;
using CDPIUI.Core.Store.ViewModels;
using CDPIUI.Shared;
using CDPIUI.Shared.Models;
using CDPIUI.Shared.PrettyErrorConversionService;

namespace CDPIUI.Core.Store;

// The installation of one queue item, from the download or the local pack to the item database.
public partial class StoreHelper
{
    private async Task ProcessAsync(QueueItemModel qi)
    {
        using var operationSource = new CancellationTokenSource();
        _cancellationTokenSource = operationSource;
        _cancellationToken = operationSource.Token;

        bool installed = false;
        try
        {
            qi.Status = "GETR";
            qi.DownloadStage = qi.Status;
            ItemDownloadStageChanged?.Invoke(Tuple.Create(qi.OperationId, qi.Status));
            installed = await InstallItem(qi);
            qi.Status = operationSource.IsCancellationRequested && !installed ? "CANC" : "END";
            qi.DownloadStage = qi.Status;
            ItemDownloadStageChanged?.Invoke(Tuple.Create(qi.OperationId, qi.Status));
        }
        catch (Exception ex)
        {
            // The exception was swallowed and the item stayed in GETR/WORK with no error shown.
            Logger.Instance.CreateErrorLog(nameof(StoreHelper), $"Installation of {qi.ItemId} failed: {ex}");
            qi.Status = "END";
            qi.DownloadStage = qi.Status;
            ItemInstallingErrorHappens?.Invoke(Tuple.Create(qi.OperationId, ErrorModel.OnlyErrorCode(StoreInstallErrors.FromException(ex))));
            ItemDownloadStageChanged?.Invoke(Tuple.Create(qi.OperationId, qi.Status));
        }
        finally
        {
            _onlineItemsInstallationService.CompleteWork();
            _cancellationTokenSource = null;
            _cancellationToken = null;
        }
        ItemActionsStopped?.Invoke(qi.ItemId);

        // Only an installed update leaves the list; a failed one is still available.
        var _item = installed ? UpdatesAvailableList.FirstOrDefault(x => x.StoreId == qi.ItemId) : null;
        if (_item != null)
        {
            UpdatesAvailableList.Remove(_item);
        }

        lock (SyncRoot)
        {
            _queueManagerService.CurrentDownloadingItem = null;
            _queueManagerService.TryProcessNext();
        }
    }

    private async Task<bool> InstallItem(QueueItemModel qi)
    {
        CancellationToken token = _cancellationToken.GetValueOrDefault();
        using IDisposable? ownership = await _itemMutations.WaitToEnterAsync(qi.ItemId, token);
        if (ownership == null || token.IsCancellationRequested)
            return false;

        bool wasInstalled = DatabaseHelper.Instance.IsItemInstalled(qi.ItemId);
        using StoreFirstInstallStage? firstInstall = CreateFirstInstallStage(qi, wasInstalled);
        bool localPackPublished = false;
        var result = await InstallItemWorker(qi, firstInstall, () => localPackPublished = true);

        if (!result.Success && _cancellationToken?.IsCancellationRequested == true && firstInstall?.IsPublished != true)
            return false;

        if (!result.Success)
        {
            ErrorModel errorModel;
            if (!result.ErrorHappens || result.Error == null)
            {
                errorModel = StoreInstallErrors.FromCode(PrettyErrorCode.UNKNOWN);
            }
            else
            {
                errorModel = result.Error;
            }

            ItemInstallingErrorHappens?.Invoke(Tuple.Create(qi.OperationId, errorModel));
            if (string.IsNullOrEmpty(qi.PackFilePath))
                AddItemToDownloadFailureList(qi.ItemId, qi.OperationId, qi.Version, errorModel.ErrorCode);

            try
            {
                // A rejected local pack never acquired the final folder for failure cleanup.
                bool canClean = string.IsNullOrEmpty(qi.PackFilePath) || localPackPublished;
                if (!wasInstalled && canClean && firstInstall?.CanUseExistingFailureCleanup != false)
                {
                    if (await TryRemoveItemWhileOwnedAsync(qi.ItemId))
                        StoreItemFolders.DeleteFolderWithoutRecord(qi.ItemId);
                }
            }
            catch (Exception ex)
            {
                Logger.Instance.CreateWarningLog(nameof(StoreHelper), $"Cannot clean up {qi.ItemId} after a failed installation: {ex.Message}");
            }
            return false;
        }
        return true;
    }

    private static StoreFirstInstallStage? CreateFirstInstallStage(QueueItemModel qi, bool wasInstalled)
    {
        if (wasInstalled || !string.IsNullOrEmpty(qi.PackFilePath) || !StoreItemIds.IsValid(qi.ItemId) ||
            qi.ItemId == SharedConstants.ApplicationStoreId || qi.ItemId == SharedConstants.LocalUserItemsId)
            return null;

        string itemsDirectory = Directories.StoreItemsDirectory;
        // A redirected Items folder might be on a different volume from the staging directory.
        if (Directory.Exists(itemsDirectory) &&
            (File.GetAttributes(itemsDirectory) & FileAttributes.ReparsePoint) != 0)
            return null;

        string itemFolder = Path.Combine(itemsDirectory, qi.ItemId);
        return Path.Exists(itemFolder) ? null : new StoreFirstInstallStage(itemFolder);
    }

    private async Task<OperationResultModel<EmptyResult>> InstallItemWorker(
        QueueItemModel qi, StoreFirstInstallStage? firstInstall, Action onLocalPackPublished)
    {
        string id = qi.ItemId;
        string packFilePath = qi.PackFilePath;
        bool isLocalPack = !string.IsNullOrEmpty(packFilePath);
        NowProcessItemActions?.Invoke(id);

        if (!StoreItemIds.IsValid(id))
            return OperationResultModel<EmptyResult>
                .FailureResult(ErrorModel.OnlyErrorCode(StoreInstallErrors.FromException(new InvalidDataException($"Invalid store item id: {id}"))));

        List<Tuple<string, string>> requiredItems = [];
        bool restartAfterUpdate = false;
        bool finishCommittedFileUpdate = false;
        DatabaseStoreItem? stagedItem = null;
        CancellationToken cancellationToken = _cancellationToken.GetValueOrDefault();
        if (DatabaseHelper.Instance.IsItemInstalled(id))
        {
            if (firstInstall != null)
                return OperationResultModel<EmptyResult>.FailureResult(
                    ErrorModel.OnlyErrorCode(StoreInstallErrors.FromException(
                        new IOException("An item was registered during the first installation."))));

            DatabaseStoreItem installedItem = DatabaseHelper.Instance.GetItemById(id);
            requiredItems = installedItem.RequiredItemIds;
            if (ShouldPrepareInstalledPrimaryAssets(id, installedItem.Type, isLocalPack))
            {
                stagedItem = installedItem;
            }
            else
            {
                var stopped = await StopInstalledItemAsync(installedItem);
                if (!stopped.Success)
                    return stopped;
            }
        }

        if (cancellationToken.IsCancellationRequested)
            return OperationResultModel<EmptyResult>.UnSuccessResult();

        string itemsDirectory = Directories.StoreItemsDirectory;
        string itemFolder = Path.Combine(itemsDirectory, id);

        // An ordinary local pack validates its metadata before replacing the entire folder.
        if (stagedItem == null && firstInstall == null && (!isLocalPack || id == SharedConstants.ApplicationStoreId))
        {
            var createDirResult = StoreItemFolders.CreateItemDirectory(id, itemFolder, qi.CleanDirectoryBeforeInstalling);
            if (createDirResult.ErrorHappens)
                return createDirResult;
        }

        RepoItemModel item;
        string tag;
        string downloadUrl;

        if (!isLocalPack)
        {
            var onlineDownloadResult = await DownloadItemOnline(id, qi, firstInstall,
                stagedItem is DatabaseStoreItem installed ? () => PrepareInstalledDestinationAsync(installed) : null);

            PreparedAssetPublication? publication = _onlineItemsInstallationService.DownloadWorker?.PreparedPublication;
            if (!onlineDownloadResult.Success)
            {
                if (stagedItem != null && restartAfterUpdate && !qi.CleanDirectoryBeforeInstalling &&
                    publication == PreparedAssetPublication.Unchanged)
                    await ComponentTasksManager.Instance.CreateAndRunNewTask(id);
                return onlineDownloadResult.ToEmptyResult();
            }

            item = onlineDownloadResult.Result.Item3;
            tag = onlineDownloadResult.Result.Item1;
            downloadUrl = onlineDownloadResult.Result.Item2;
            finishCommittedFileUpdate = stagedItem != null && CanFinishCommittedFileUpdate(
                publication, qi.CleanDirectoryBeforeInstalling, item);
        }
        else
        {
            _onlineItemsInstallationService.CreateDownloadWorker(qi, _cancellationTokenSource!);

            if (cancellationToken.IsCancellationRequested)
                return OperationResultModel<EmptyResult>.UnSuccessResult();

            var offlineCopyResult = LocalPackItemReader.Prepare(qi, GetItemInfoFromStoreId, itemsDirectory, cancellationToken);

            if (!offlineCopyResult.Success)
                return offlineCopyResult.ToEmptyResult();

            onLocalPackPublished();
            item = offlineCopyResult.Result.Item3;
            tag = offlineCopyResult.Result.Item1;
            downloadUrl = offlineCopyResult.Result.Item2;
        }

        if (!finishCommittedFileUpdate && cancellationToken.IsCancellationRequested)
            return OperationResultModel<EmptyResult>
                .UnSuccessResult();

        if (firstInstall != null)
        {
            try
            {
                if (!firstInstall.PublishUnlessCancelled(_cancellationToken.GetValueOrDefault()))
                    return OperationResultModel<EmptyResult>.UnSuccessResult();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return OperationResultModel<EmptyResult>.FailureResult(
                    ErrorModel.OnlyErrorCode(StoreInstallErrors.FromException(ex)));
            }
        }

        if (id == SharedConstants.ApplicationStoreId)
            return await PrepareApplicationUpdate(itemFolder);

        // Once the sole file has committed, finish the corresponding record without running any install actions.
        CancellationToken? registrationToken = finishCommittedFileUpdate ? CancellationToken.None : _cancellationToken;
        var addResult = await _itemRegistrar.AddItemToDatabase(tag, downloadUrl, itemFolder, item, requiredItems, registrationToken);
        if (restartAfterUpdate)
            await ComponentTasksManager.Instance.CreateAndRunNewTask(id);
        return addResult;

        async Task<OperationResultModel<EmptyResult>> PrepareInstalledDestinationAsync(DatabaseStoreItem installedItem)
        {
            var stopped = await StopInstalledItemAsync(installedItem);
            if (!stopped.Success)
                return stopped;

            if (cancellationToken.IsCancellationRequested)
                return OperationResultModel<EmptyResult>.UnSuccessResult();

            return StoreItemFolders.CreateItemDirectory(id, itemFolder, qi.CleanDirectoryBeforeInstalling);
        }

        async Task<OperationResultModel<EmptyResult>> StopInstalledItemAsync(DatabaseStoreItem installedItem)
        {
            // Running executables cannot be overwritten (issue #37).
            ComponentStopResult? stop = await StopComponentForFileChanges(installedItem, cancellationToken);
            if (stop is not ComponentStopResult confirmed)
                return OperationResultModel<EmptyResult>.FailureResult(StoreInstallErrors.FromCode(PrettyErrorCode.TIMEOUT));
            restartAfterUpdate = confirmed.WasRunning;
            return OperationResultModel<EmptyResult>.SuccessResult();
        }
    }

    internal static bool ShouldPrepareInstalledPrimaryAssets(string itemId, string? installedType, bool isLocalPack) =>
        !isLocalPack && (installedType is "component" or "addon") &&
        itemId != SharedConstants.ApplicationStoreId && itemId != SharedConstants.LocalUserItemsId;

    internal static bool CanFinishCommittedFileUpdate(
        PreparedAssetPublication? publication, bool cleanDirectory, RepoItemModel item) =>
        publication == PreparedAssetPublication.SingleFileCommitted && !cleanDirectory &&
        string.IsNullOrEmpty(item.before_install_actions) && string.IsNullOrEmpty(item.after_install_actions);

    private async Task<OperationResultModel<EmptyResult>> PrepareApplicationUpdate(string itemFolder)
    {
        if (State.IsApplicationBuildAsMsi)
            return OperationResultModel<EmptyResult>.SuccessResult();

        _applicationUpdateService = new();
        var gettingPatchReadyResult = await _applicationUpdateService
            .GetPatchReadyToInstall(
            Path.Combine(itemFolder, "patch.cdpipatch"),
            _onlineItemsInstallationService.DownloadWorker);

        _applicationUpdateService = null;
        return gettingPatchReadyResult;
    }

    private async Task<OperationResultModel<Tuple<string, string, RepoItemModel>>> DownloadItemOnline(
        string itemId, QueueItemModel qi, StoreFirstInstallStage? firstInstall,
        Func<Task<OperationResultModel<EmptyResult>>>? prepareInstalledDestination)
    {
        RepoItemModel item;
        string tag;
        string downloadUrl;

        item = GetItemInfoFromStoreId(itemId);

        if (item == null)
        {
            return OperationResultModel<Tuple<string, string, RepoItemModel>>
                .FailureResult(StoreInstallErrors.FromCode(PrettyErrorCode.ITEM_NOT_FOUND));
        }

        // Set by ProcessAsync for the whole installation.
        var result = await _onlineItemsInstallationService.DownloadAndInstallItemFromOnlineStore(
            qi, item, _cancellationTokenSource!, firstInstall, prepareInstalledDestination);

        if (!result.Success && result.ErrorHappens)
        {
            return OperationResultModel<Tuple<string, string, RepoItemModel>>.FailureResult(result.Error!);
        }

        if (!result.Success && !result.ErrorHappens)
        {
            return OperationResultModel<Tuple<string, string, RepoItemModel>>
                .UnSuccessResult();
        }

        if (result.Result == null || result.Result.version == null || result.Result.link == null)
            return OperationResultModel<Tuple<string, string, RepoItemModel>>
                .FailureResult(ErrorModel.OnlyErrorCode(PrettyErrorCode.NULL_REFERENCE));

        tag = result.Result.version;
        downloadUrl = result.Result.link;

        return OperationResultModel<Tuple<string, string, RepoItemModel>>
            .SuccessResult(Tuple.Create(tag, downloadUrl, item));
    }

    private static async Task<ComponentStopResult?> StopComponentForFileChanges(
        DatabaseStoreItem item, CancellationToken cancellationToken = default)
    {
        if (item.Type != "component")
            return new ComponentStopResult(WasRunning: false);

        try
        {
            ComponentStopResult? stop = await PipeClientService.Instance.ConfirmComponentStopAsync(item.Id!, cancellationToken);
            if (stop != null)
                return stop;

            Logger.Instance.CreateWarningLog(nameof(StoreHelper), $"The tray did not confirm that {item.Id} stopped.");
        }
        catch (Exception error)
        {
            Logger.Instance.CreateWarningLog(nameof(StoreHelper), $"Cannot confirm the stop of {item.Id}: {error.Message}");
        }

        return null;
    }
}
