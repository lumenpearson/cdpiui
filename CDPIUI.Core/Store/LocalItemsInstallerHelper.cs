using CDPIUI.Core.Basic;
using CDPIUI.Core.JSON;
using CDPIUI.Core.System;
using CDPIUI.Shared;
using CDPIUI.Shared.Basic.Filesystem;
using Newtonsoft.Json;

namespace CDPIUI.Core.Store;

public class LocalItemInitModel
{
    public string? StoreId { get; set; }
    public string? Type { get; set; }
    public string? Version { get; set; }
    public string? Name { get; set; }
    public string? Icon { get; set; }

    [JsonIgnore]
    public string ReadyToUseIcon { get; internal set; } = LocalPackPreviewIcon.DefaultUri;

    public List<string[]>? Requirements { get; set; }
    public string? ShortName { get; set; }
    public string? Color { get; set; }
    public string? Developer { get; set; }
    public string? BeforeInstallActions { get; set; }
    public string? AfterInstallActions { get; set; }
    public string? ExecutableFile { get; set; }
}

public class LocalItemsInstallerHelper
{
    private readonly string _tempDirectory;

    private const string AppTempDirectory = "TempFiles";
    private const string DownloadManagerDirectory = "Offline";

    public Action<string>? ErrorHappens;

    private static LocalItemsInstallerHelper? _instance;
    private static readonly object SyncRoot = new object();

    public static LocalItemsInstallerHelper Instance
    {
        get
        {
            lock (SyncRoot)
            {
                _instance ??= new LocalItemsInstallerHelper();
                return _instance;
            }
        }
    }

    // Files an unsigned pack may not bring: programs, libraries, drivers, installers and scripts.
    private static readonly List<string> UnsignedPackSkippedFiles =
    [
        "*.exe", "*.dll", "*.sys", "*.msi", "*.com", "*.scr", "*.cpl", "*.bat", "*.cmd",
        "*.ps1", "*.vbs", "*.vbe", "*.js", "*.jse", "*.wsf", "*.hta", "*.lnk", "*.url",
    ];

    private LocalItemsInstallerHelper()
    {
        string localAppData = CDPIUI.Core.Data.Directories.DataDirectory;
        _tempDirectory = Path.Combine(localAppData, AppTempDirectory, DownloadManagerDirectory);
    }

    public async Task<LocalItemInitModel?> ImportStoreItemPackFile(string itemPackFile, Action<string>? onError = null)
    {
        string tempFolderName = FileSystemService.GetNewTempFileName("ap");
        string tempDestination = Path.Combine(_tempDirectory, tempFolderName);

        bool isCatalogCheckRequired = string.Equals(Path.GetExtension(itemPackFile), ".cdpisignedpack", StringComparison.OrdinalIgnoreCase);
        List<string> filesToSkip = isCatalogCheckRequired ? [] : UnsignedPackSkippedFiles;
        VerifiedArchiveSnapshot? verifiedPack = null;

        try
        {
            LocalItemInitModel? localItemInitModel;
            if (isCatalogCheckRequired)
            {
                verifiedPack = await ZipService.ExtractVerifiedZip(itemPackFile, "/", tempDestination);
                localItemInitModel = ReadInitFile(verifiedPack);
            }
            else
            {
                await ZipService.ExtractZip(itemPackFile, "/", tempDestination, filesToSkip: filesToSkip);
                string initFilePath = Path.Combine(tempDestination, "init.json");
                localItemInitModel = File.Exists(initFilePath)
                    ? JSONConvertor.LoadJson<LocalItemInitModel>(initFilePath)
                    : null;
            }

            // An empty init.json or "null" is not a pack either.
            if (localItemInitModel == null)
            {
                TryDeleteDirectory(tempDestination);
                string error = "ERR_LOCAL_ITEM_UNSUPPORTED";
                (onError ?? ErrorHappens)?.Invoke(error);
                return null;
            }

            verifiedPack?.ExtractTo(tempDestination);
            localItemInitModel.ReadyToUseIcon = LocalPackPreviewIcon.GetBundledImageUri(localItemInitModel.Icon);
            string? iconPath = LocalPackPreviewIcon.GetPackImagePath(tempDestination, localItemInitModel.Icon);
            if (iconPath != null)
            {
                ArchivePaths.EnsureNoReparsePoints(tempDestination, iconPath);
                if (File.Exists(iconPath))
                {
                    string iconDirectory = Path.Combine(_tempDirectory, $"{tempFolderName}_ICONDATA");
                    string previewPath = Path.Combine(iconDirectory, Path.GetFileName(iconPath));

                    ArchivePaths.EnsureNoReparsePoints(_tempDirectory, previewPath);
                    Directory.CreateDirectory(iconDirectory);
                    File.Copy(iconPath, previewPath, overwrite: true);
                    localItemInitModel.ReadyToUseIcon = previewPath;
                }
            }

            if (localItemInitModel.StoreId == SharedConstants.ApplicationStoreId || localItemInitModel.StoreId == SharedConstants.LocalUserItemsId)
            {
                throw new AccessViolationException("StoreId is protected by security policy");
            }
            if (!StoreItemIds.IsValid(localItemInitModel.StoreId))
            {
                throw new InvalidDataException("StoreId is not a valid identifier");
            }

            Directory.Delete(tempDestination, recursive: true);

            if (!isCatalogCheckRequired)
                localItemInitModel.ExecutableFile = null;
            return localItemInitModel;
        }
        catch (Exception ex)
        {
            string error = HandleError(ex);
            (onError ?? ErrorHappens)?.Invoke(error);
            return null;
        }
        finally
        {
            verifiedPack?.Dispose();
        }
    }

    public async Task BeginLocalItemInstalling(string itemPackFile, Action<string>? onError = null, CancellationToken cancellationToken = default)
    {
        string tempFolderName = FileSystemService.GetNewTempFileName("ap");
        string tempDestination = Path.Combine(_tempDirectory, tempFolderName);

        bool isCatalogCheckRequired = string.Equals(Path.GetExtension(itemPackFile), ".cdpisignedpack", StringComparison.OrdinalIgnoreCase);
        List<string> filesToSkip = isCatalogCheckRequired ? [] : UnsignedPackSkippedFiles;
        VerifiedArchiveSnapshot? verifiedPack = null;

        try
        {
            LocalItemInitModel? localItemInitModel;
            if (isCatalogCheckRequired)
            {
                verifiedPack = await ZipService.ExtractVerifiedZip(itemPackFile, "/", tempDestination);
                localItemInitModel = ReadInitFile(verifiedPack);
            }
            else
            {
                await ZipService.ExtractZip(itemPackFile, "/", tempDestination, filesToSkip: filesToSkip);
                string initFilePath = Path.Combine(tempDestination, "init.json");
                localItemInitModel = File.Exists(initFilePath)
                    ? JSONConvertor.LoadJson<LocalItemInitModel>(initFilePath)
                    : null;
            }

            // An empty init.json or "null" is not a pack either.
            if (localItemInitModel == null)
            {
                TryDeleteDirectory(tempDestination);
                string error = "ERR_LOCAL_ITEM_UNSUPPORTED";
                (onError ?? ErrorHappens)?.Invoke(error);
                return;
            }
            if (!StoreItemIds.IsValid(localItemInitModel.StoreId) ||
                localItemInitModel.StoreId == SharedConstants.ApplicationStoreId ||
                localItemInitModel.StoreId == SharedConstants.LocalUserItemsId)
            {
                throw new InvalidDataException("StoreId is not allowed for a local pack");
            }

            if (cancellationToken.IsCancellationRequested)
                return;
            if (verifiedPack != null)
            {
                VerifiedArchiveSnapshot ownedPack = verifiedPack;
                verifiedPack = null;
                StoreHelper.Instance.AddVerifiedPackToQueue(localItemInitModel.StoreId!, ownedPack);
            }
            else
            {
                StoreHelper.Instance.AddItemToQueue(localItemInitModel.StoreId!, packFile: tempDestination);
            }
            return;
        }
        catch (Exception ex)
        {
            string error = HandleError(ex);
            (onError ?? ErrorHappens)?.Invoke(error);
            return;
        }
        finally
        {
            verifiedPack?.Dispose();
        }
    }

    private static LocalItemInitModel? ReadInitFile(VerifiedArchiveSnapshot snapshot) =>
        JSONConvertor.DeserializeObject<LocalItemInitModel>(snapshot.ReadText("init.json"));

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Instance.CreateWarningLog(nameof(LocalItemsInstallerHelper), $"Cannot delete \"{path}\": {ex.Message}");
        }
    }

    private string HandleError(Exception ex)
    {
        return ErrorsHelper.Convertor.GetPrettyErrorCode("ERR_LOCAL_ITEM_INSTALLING", ex);
    }
}
