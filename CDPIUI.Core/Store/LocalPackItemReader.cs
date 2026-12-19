using CDPIUI.Core.Basic;
using CDPIUI.Core.JSON;
using CDPIUI.Core.Store.Queue;
using CDPIUI.Core.Store.ViewModels;
using CDPIUI.Core.System;
using CDPIUI.Shared;
using CDPIUI.Shared.Models;
using CDPIUI.Shared.PrettyErrorConversionService;

namespace CDPIUI.Core.Store;

/// <summary>
/// Moves a local pack into its item folder and describes it as a Store item.
/// </summary>
internal static class LocalPackItemReader
{
    /// <summary>
    /// Returns the version, the download URL (none for a local pack) and the item.
    /// </summary>
    /// <param name="getItemInfo">Finds the catalog entry of the application update.</param>
    /// <param name="itemsDirectory">Root of the current Store item folders</param>
    /// <param name="publication">Retains the previous item until registration commits.</param>
    /// <param name="cancellationToken">Cancels before the pack is published.</param>
    public static OperationResultModel<Tuple<string?, string?, RepoItemModel>> Prepare(
        QueueItemModel qi,
        Func<string, RepoItemModel?> getItemInfo,
        string itemsDirectory,
        StoreItemFolders.LocalPackPublication publication,
        CancellationToken cancellationToken = default)
    {
        string id = qi.ItemId;
        string packFilePath = qi.PackFilePath!;
        VerifiedArchiveSnapshot? verifiedPack = qi.VerifiedPack;
        string itemFolder = Path.Combine(itemsDirectory, id);
        RepoItemModel? item = null;
        string? tag = string.Empty;

        if (id != SharedConstants.ApplicationStoreId)
        {
            LocalItemInitModel? manifest;
            if (verifiedPack != null)
            {
                manifest = ReadInitFile(verifiedPack);
            }
            else
            {
                string initFilePath = Path.Combine(packFilePath, "init.json");
                manifest = File.Exists(initFilePath) ? ReadInitFile(initFilePath) : null;
            }
            if (manifest == null || ((verifiedPack != null || qi.OwnsPreviewFolder) &&
                (!StoreItemIds.IsOrdinaryItem(id) || !string.Equals(id, manifest.StoreId, StringComparison.Ordinal))))
                return OperationResultModel<Tuple<string?, string?, RepoItemModel>>
                    .FailureResult(StoreInstallErrors.FromCode(PrettyErrorCode.PACK_NOT_SUPPORTED_TYPE));

            item = CreateItem(qi, manifest);
            tag = manifest.Version;
        }

        if (cancellationToken.IsCancellationRequested)
            return OperationResultModel<Tuple<string?, string?, RepoItemModel>>.UnSuccessResult();

        var copyResult = verifiedPack != null
            ? StoreItemFolders.CopyVerifiedLocalPack(id, itemFolder, verifiedPack, publication, cancellationToken)
            : StoreItemFolders.CopyLocalPack(id, itemFolder, packFilePath, publication, cancellationToken);
        if (!copyResult.Success)
            return copyResult.Error == null
                ? OperationResultModel<Tuple<string?, string?, RepoItemModel>>.UnSuccessResult()
                : OperationResultModel<Tuple<string?, string?, RepoItemModel>>.FailureResult(copyResult.Error);

        if (id == SharedConstants.ApplicationStoreId)
            item = getItemInfo(id);
        if (item == null)
            return OperationResultModel<Tuple<string?, string?, RepoItemModel>>
                .FailureResult(StoreInstallErrors.FromCode(PrettyErrorCode.NULL_REFERENCE));

        return OperationResultModel<Tuple<string?, string?, RepoItemModel>>
            .SuccessResult(Tuple.Create<string?, string?, RepoItemModel>(tag, null, item));
    }

    private static LocalItemInitModel? ReadInitFile(string initFilePath)
    {
        try
        {
            return JSONConvertor.LoadJson<LocalItemInitModel>(initFilePath);
        }
        catch (Exception ex)
        {
            Logger.Instance.CreateErrorLog(nameof(StoreHelper), $"Cannot read \"{initFilePath}\": {ex.Message}");
            return null;
        }
    }

    private static LocalItemInitModel? ReadInitFile(VerifiedArchiveSnapshot snapshot)
    {
        try
        {
            return JSONConvertor.DeserializeObject<LocalItemInitModel>(snapshot.ReadText("init.json"));
        }
        catch (Exception ex)
        {
            Logger.Instance.CreateErrorLog(nameof(StoreHelper), $"Cannot read the verified pack manifest: {ex.Message}");
            return null;
        }
    }

    private static RepoItemModel CreateItem(QueueItemModel qi, LocalItemInitModel localItemInitModel)
    {
        return new()
        {
            store_id = qi.ItemId,
            type = localItemInitModel.Type ?? "configlist",
            name = localItemInitModel.Name ?? localItemInitModel.ShortName ?? qi.ItemId,
            short_name = localItemInitModel.ShortName ?? qi.ItemId,
            // An unsigned pack is only a set of presets and lists: it cannot name the executable
            // the tray starts elevated, and it cannot run install actions.
            target_executable_file = qi.VerifiedPack != null ? localItemInitModel.ExecutableFile : null,
            filetype = "localPack",
            version_control = "local",
            icon = localItemInitModel.Icon,
            developer = localItemInitModel.Developer,
            background = localItemInitModel.Color,
            dependencies = localItemInitModel.Requirements,
            before_install_actions = qi.VerifiedPack != null ? localItemInitModel.BeforeInstallActions : null,
            after_install_actions = qi.VerifiedPack != null ? localItemInitModel.AfterInstallActions : null,
        };
    }
}
