using System.Collections.Generic;
using System.Diagnostics;
using CDPIUI.Core.Basic;
using CDPIUI.Core.Data;
using CDPIUI.Core.Store.Network;
using CDPIUI.Core.Store.Network.Models;
using CDPIUI.Core.Store.Queue;
using CDPIUI.Core.Store.ViewModels;
using CDPIUI.Shared;
using CDPIUI.Shared.Basic.Filesystem;
using CDPIUI.Shared.Extensions;
using CDPIUI.Shared.Models;
using CDPIUI.Shared.PrettyErrorConversionService;

namespace CDPIUI.Core.Store;

internal enum ItemsVersionControlTypes
{
    git_only_last,
    git,
    several_repos,
    subscription,
}

internal class OnlineItemsInstallationService(HttpClient? downloadClient = null)
{
    // Trial values pending compatibility checks for the supported package routes.
    private static readonly RequestWorker.ResponseBudget ComponentAssetBudget =
        new(256 * 1024 * 1024, TimeSpan.FromMinutes(30));

    public DownloadWorker? DownloadWorker { get; private set; }
    public required APIWorker APIWorker { get; init; }

    public event Action<Tuple<string, double>>? DownloadSpeedChanged;
    public event Action<Tuple<string, double>>? DownloadProgressChanged;
    public event Action<Tuple<string, TimeSpan>>? TimeRemainingChanged;
    public event Action<Tuple<string, string>>? DownloadStageChanged;

    public event Action<Tuple<string, ErrorModel>>? DownloadWorkerErrorHappens;

    public async Task<OperationResultModel<ILinkModel>> DownloadAndInstallItemFromOnlineStore(
        QueueItemModel qi,
        RepoItemModel item,
        CancellationTokenSource cancellationTokenSource,
        StoreFirstInstallStage? firstInstall,
        Func<Task<OperationResultModel<EmptyResult>>>? prepareInstalledDestination = null)
    {
        CreateDownloadWorker(qi, cancellationTokenSource);

        var result = await InstallationWorker(qi, item, firstInstall, prepareInstalledDestination);

        return result;
    }

    internal void CompleteWork()
    {
        DeleteDownloadWorker();
    }

    public Task<bool> ApplyEmittedDownloadsAsync(string? actions, string itemFolder) =>
        ApplyEmittedDownloadsAsync(actions, itemFolder, DownloadWorker);

    internal static Task<bool> ApplyEmittedDownloadsAsync(
        string? actions, string itemFolder, DownloadWorker? worker, DownloadWorker.AssetPreparationLimits? limits = null)
    {
        if (string.IsNullOrEmpty(actions))
            return Task.FromResult(true);

        var phaseLimits = limits ?? DownloadWorker.ActionAssetPreparationLimits;
        CancellationToken cancellationToken = worker?.CallerCancellation ?? CancellationToken.None;
        var assets = new List<DownloadLinkModel>();
        ReadOnlySpan<char> remaining = actions.AsSpan();
        while (!remaining.IsEmpty && !cancellationToken.IsCancellationRequested)
        {
            int end = remaining.IndexOf(';');
            ReadOnlySpan<char> action = end < 0 ? remaining : remaining[..end];
            remaining = end < 0 ? default : remaining[(end + 1)..];
            if (cancellationToken.IsCancellationRequested)
                break;

            DownloadLinkModel? asset = ParseActionDownload(action);
            if (asset == null)
                continue;

            assets.Add(asset);
            if (assets.Count > phaseLimits.MaxAssets)
                break;
        }

        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(false);
        if (assets.Count == 0)
            return Task.FromResult(true);
        if (worker == null)
            throw new InvalidOperationException("The download worker is not created.");

        return worker.PrepareAndApplyActionAssetsAsync(assets, itemFolder, phaseLimits);
    }

    private static DownloadLinkModel? ParseActionDownload(ReadOnlySpan<char> action)
    {
        const string prefix = "DOWNLOAD=";
        const string separator = "$SEPARATOR";
        if (!action.StartsWith(prefix, StringComparison.Ordinal))
            return null;

        ReadOnlySpan<char> fields = action[prefix.Length..];
        int urlEnd = fields.IndexOf(separator, StringComparison.Ordinal);
        if (urlEnd < 0)
            return null;

        string url = fields[..urlEnd].ToString();
        fields = fields[(urlEnd + separator.Length)..];
        int filenameEnd = fields.IndexOf(separator, StringComparison.Ordinal);
        string filename = (filenameEnd < 0 ? fields : fields[..filenameEnd]).ToString();

        // Both come from item metadata: download only over HTTPS and only into the item folder.
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException($"Only HTTPS downloads are allowed: {url}");
        if (string.IsNullOrWhiteSpace(filename) || filename != Path.GetFileName(filename) ||
            filename == "." || filename == ".." || filename.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException($"Invalid download file name: {filename}");

        ReadOnlySpan<char> digest = default;
        if (filenameEnd >= 0)
        {
            fields = fields[(filenameEnd + separator.Length)..];
            int digestEnd = fields.IndexOf(separator, StringComparison.Ordinal);
            digest = (digestEnd < 0 ? fields : fields[..digestEnd]).Trim();
        }

        return new DownloadLinkModel
        {
            link = url,
            target_executable_file = filename,
            type = Path.GetExtension(FileSystemService.GetFileNameFromUrl(url)),
            sha256 = digest.IsEmpty ? null : digest.ToString(),
        };
    }


    private async Task<OperationResultModel<ILinkModel>> InstallationWorker(
        QueueItemModel qi, RepoItemModel item, StoreFirstInstallStage? firstInstall,
        Func<Task<OperationResultModel<EmptyResult>>>? prepareInstalledDestination)
    {
        string id = qi.ItemId;
        string version = qi.Version;

        bool restartFlag = false;

        string itemFolder = Path.Combine(Directories.StoreItemsDirectory, id);

        string downloadUrl = "";
        string tag = "";

        var linksResult = await GetDownloadLinksForItem(item, version);

        if (!linksResult.Success || linksResult.ErrorHappens)
        {
            linksResult.Error.Object = id;
            Logger.Instance.CreateErrorLog(nameof(OnlineItemsInstallationService), $"{linksResult.Error.ErrorCode} exception happens.");
            linksResult.Error.ErrorCode = $"ERR_ONLINE_DOWNLOAD_{linksResult.Error.ErrorCode}";
            return OperationResultModel<ILinkModel>.FailureResult(linksResult.Error);
        }

        qi.Status = "WORK";

        if (DownloadWorker == null || linksResult.Result == null)
            return OperationResultModel<ILinkModel>
                .FailureResult(ErrorModel.OnlyErrorCode(PrettyErrorCode.NULL_REFERENCE));

        if (prepareInstalledDestination != null)
        {
            return await InstallPreparedAssetsAsync(DownloadWorker, linksResult.Result, item, id, itemFolder,
                prepareInstalledDestination);
        }

        if (firstInstall != null)
        {
            try
            {
                itemFolder = CanStageDownloads(item, linksResult.Result)
                    ? firstInstall.CreateStagingDirectory()
                    : firstInstall.CreateCanonicalFolder();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return OperationResultModel<ILinkModel>.FailureResult(
                    ErrorModel.OnlyErrorCode(StoreInstallErrors.FromException(ex)));
            }
        }

        foreach (var downloadLink in linksResult.Result)
        {
            DownloadLinkModel? downloadLinkModel = GetDownloadAsset(downloadLink, item);
            if (downloadLinkModel == null)
            {
                return OperationResultModel<ILinkModel>
                    .FailureResult(ErrorModel.OnlyErrorCode(PrettyErrorCode.UNKNOWN));
            }

            FileExtensionTypes filetype = downloadLinkModel.type.ToEnum(FileExtensionTypes.temp);

            bool result = await DownloadWorker.DownloadAndExtractAsync(
                downloadLinkModel.link!,
                itemFolder,
                extractArchive: FileSystemService.CompressedFileTypes.Contains(filetype),
                extractSkipFiletypes: [],
                extractRootFolder: downloadLinkModel.archive_root_folder,
                executableFileName: downloadLinkModel.target_executable_file,
                filetype: filetype,
                removeAfterAction: downloadLinkModel.actions == "remove",
                expectedSha256: downloadLinkModel.sha256
            );

            if (DownloadWorker.IsRestartNeeded)
            {
                restartFlag = true;
            }

            if (!result)
                return OperationResultModel<ILinkModel>
                    .FailureResult(DownloadWorker.LastError);

            downloadUrl = downloadLinkModel.link ?? downloadUrl;
            if (!string.IsNullOrEmpty(downloadLinkModel.version))
                tag = downloadLinkModel.version;
        }

        if (restartFlag)
            CoreEvents.Instance.InvokeRestartRequired(id);

        return OperationResultModel<ILinkModel>.SuccessResult(new APILinkModel()
        {
            link = downloadUrl,
            version = tag
        });
    }

    private static async Task<OperationResultModel<ILinkModel>> InstallPreparedAssetsAsync(
        DownloadWorker worker, IReadOnlyList<ILinkModel> links, RepoItemModel item, string itemId, string itemFolder,
        Func<Task<OperationResultModel<EmptyResult>>> prepareInstalledDestination)
    {
        var assets = new List<DownloadLinkModel>();
        foreach (ILinkModel link in links)
        {
            DownloadLinkModel? asset = GetDownloadAsset(link, item);
            if (asset == null)
                return OperationResultModel<ILinkModel>.FailureResult(ErrorModel.OnlyErrorCode(PrettyErrorCode.UNKNOWN));
            assets.Add(asset);
        }

        var result = await worker.PrepareAndApplyComponentAssetsAsync(assets, itemFolder, prepareInstalledDestination);
        if (!result.Success)
        {
            return result.ErrorHappens
                ? OperationResultModel<ILinkModel>.FailureResult(result.Error)
                : OperationResultModel<ILinkModel>.UnSuccessResult();
        }

        if (worker.IsRestartNeeded)
            CoreEvents.Instance.InvokeRestartRequired(itemId);

        return OperationResultModel<ILinkModel>.SuccessResult(new APILinkModel
        {
            link = assets.LastOrDefault(asset => asset.link != null)?.link ?? "",
            version = assets.LastOrDefault(asset => !string.IsNullOrEmpty(asset.version))?.version ?? "",
        });
    }

    private static DownloadLinkModel? GetDownloadAsset(ILinkModel link, RepoItemModel item) => link switch
    {
        APILinkModel apiLink => new DownloadLinkModel
        {
            link = apiLink.link,
            version = apiLink.version,
            type = item.filetype,
            archive_root_folder = item.archive_root_folder,
            actions = "keep",
            target_executable_file = item.target_executable_file,
            sha256 = item.sha256,
        },
        DownloadLinkModel download => download,
        _ => null,
    };

    internal static bool CanStageDownloads(RepoItemModel item, IReadOnlyList<ILinkModel> links)
    {
        if (links.Count == 0 || !string.IsNullOrEmpty(item.before_install_actions) ||
            !string.IsNullOrEmpty(item.after_install_actions))
            return false;

        return links.All(link =>
        {
            string? type = link switch
            {
                APILinkModel => item.filetype,
                DownloadLinkModel download => download.type,
                _ => null
            };
            return type.ToEnum(FileExtensionTypes.temp) is FileExtensionTypes.archive or
                FileExtensionTypes.configPack or FileExtensionTypes.signedZip or FileExtensionTypes.lst or
                FileExtensionTypes.raw;
        });
    }

    private async Task<OperationResultModel<List<ILinkModel>>> GetDownloadLinksForItem(RepoItemModel item, string version)
    {
        if (item.version_control is null)
        {
            return OperationResultModel<List<ILinkModel>>
                .FailureResult(ErrorModel.OnlyErrorCode(PrettyErrorCode.NULL_REFERENCE));
        }

        var versionControlType = item.version_control.ToEnum<ItemsVersionControlTypes>();

        List<ILinkModel> links = [];

        switch (versionControlType)
        {
            case ItemsVersionControlTypes.git_only_last:
                var onlyLastVesionData =
                    await APIWorker.GetDownloadLinkForVersion(
                        item.version_control_link, item.filetype, version: version, preferredFile: item.preffered_to_download_file_name);

                if (onlyLastVesionData.Success && onlyLastVesionData.Result != null)
                {
                    onlyLastVesionData.Result.link = item.download_link;
                    links.Add(onlyLastVesionData.Result);
                    break;
                }

                return OperationResultModel<List<ILinkModel>>
                    .FailureResult(
                    onlyLastVesionData.ErrorHappens ? onlyLastVesionData.Error! : ErrorModel.OnlyErrorCode(PrettyErrorCode.UNKNOWN));

            case ItemsVersionControlTypes.git:
                var data =
                    await APIWorker.GetDownloadLinkForVersion(
                        item.version_control_link, item.filetype, version: version, preferredFile: item.preffered_to_download_file_name);

                if (data.Success && data.Result != null)
                {
                    links.Add(data.Result);
                    break;
                }

                return OperationResultModel<List<ILinkModel>>
                    .FailureResult(data.ErrorHappens ? data.Error! : ErrorModel.OnlyErrorCode(PrettyErrorCode.UNKNOWN));

            case ItemsVersionControlTypes.several_repos:
                var linksResult = await APIWorker.GetDownloadLinksAsync(item.files_to_download);

                if (linksResult.Success && linksResult.Result != null)
                {
                    links.AddRange(linksResult.Result);
                    break;
                }

                return OperationResultModel<List<ILinkModel>>
                    .FailureResult(linksResult.ErrorHappens ? linksResult.Error! : ErrorModel.OnlyErrorCode(PrettyErrorCode.UNKNOWN));
            case ItemsVersionControlTypes.subscription:
                links.Add(new APILinkModel()
                {
                    link = item.download_link,
                    version = "0.0.0",
                });
                break;
        }

        return OperationResultModel<List<ILinkModel>>
            .SuccessResult(links);
    }

    internal void CreateDownloadWorker(QueueItemModel item, CancellationTokenSource cancellationTokenSource)
    {
        DeleteDownloadWorker();

        // Install action downloads use the same operation worker as the item's primary assets.
        DownloadWorker = new(item.OperationId, cancellationTokenSource.Token, downloadClient, GetComponentAssetBudget(item));
        ConnectHandlersToDownloadWorker();
    }

    internal static RequestWorker.ResponseBudget? GetComponentAssetBudget(QueueItemModel item) =>
        item.ItemId == SharedConstants.ApplicationStoreId ? null : ComponentAssetBudget;

    private void DeleteDownloadWorker()
    {
        DisconnectHandlersFromDownloadWorker();

        DownloadWorker?.Dispose();
        DownloadWorker = null;
    }

    public void ConnectHandlersToDownloadWorker()
    {
        if (DownloadWorker == null)
            return;

        DownloadWorker.DownloadSpeedChanged += DownloadWorker_DownloadSpeedChanged;
        DownloadWorker.ProgressChanged += DownloadWorker_ProgressChanged;
        DownloadWorker.TimeRemainingChanged += DownloadWorker_TimeRemainingChanged;
        DownloadWorker.StageChanged += DownloadWorker_StageChanged;
        DownloadWorker.ErrorHappens += DownloadWorker_ErrorHappens;
    }

    public void DisconnectHandlersFromDownloadWorker()
    {
        if (DownloadWorker == null)
            return;

        DownloadWorker.DownloadSpeedChanged -= DownloadWorker_DownloadSpeedChanged;
        DownloadWorker.ProgressChanged -= DownloadWorker_ProgressChanged;
        DownloadWorker.TimeRemainingChanged -= DownloadWorker_TimeRemainingChanged;
        DownloadWorker.StageChanged -= DownloadWorker_StageChanged;
        DownloadWorker.ErrorHappens -= DownloadWorker_ErrorHappens;
    }

    #region Handlers

    private void DownloadWorker_DownloadSpeedChanged(Tuple<string, double> tuple)
    {
        DownloadSpeedChanged?.Invoke(tuple);
    }
    private void DownloadWorker_ProgressChanged(Tuple<string, double> tuple)
    {
        DownloadProgressChanged?.Invoke(tuple);
    }
    private void DownloadWorker_TimeRemainingChanged(Tuple<string, TimeSpan> tuple)
    {
        TimeRemainingChanged?.Invoke(tuple);
    }
    private void DownloadWorker_StageChanged(Tuple<string, string> tuple)
    {
        DownloadStageChanged?.Invoke(tuple);
    }

    private void DownloadWorker_ErrorHappens(Tuple<string, string, string> data)
    {
        DownloadWorkerErrorHappens?.Invoke(Tuple.Create(data.Item1, new ErrorModel()
        {
            ErrorCode = $"ONLINE_DOWNLOAD_{data.Item2}",
            FriendlyDescription = data.Item3,
        }));
    }

    #endregion
}
