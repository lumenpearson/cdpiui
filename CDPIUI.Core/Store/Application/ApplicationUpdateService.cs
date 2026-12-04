using System.IO.Compression;
using CDPIUI.Core.Basic;
using CDPIUI.Core.Data;
using CDPIUI.Core.Security;
using CDPIUI.Core.Store.Network;
using CDPIUI.Core.System;
using CDPIUI.Shared;
using CDPIUI.Shared.Basic.Filesystem;
using CDPIUI.Shared.Exceptions;
using CDPIUI.Shared.Exceptions.Catalog;
using CDPIUI.Shared.Models;
using CDPIUI.Shared.PrettyErrorConversionService;

namespace CDPIUI.Core.Store.Application;

internal class ApplicationUpdateService
{
    public async Task<OperationResultModel<EmptyResult>> GetPatchReadyToInstall(
        string filePath,
        DownloadWorker? downloadWorker)
    {
        string appItemDirectory = Path.Combine(Directories.StoreItemsDirectory, SharedConstants.ApplicationStoreId);

        string patchesDirectory = Path.Combine(appItemDirectory, "Patches");

        string patchDirectory = Path.Combine(
            patchesDirectory,
            Path.GetFileNameWithoutExtension(filePath));

        try
        {
            await UnpackPatch(filePath, patchDirectory);

            var catalogResult = await ValidateMainCatalog(patchDirectory);
            if (!catalogResult.Success)
                return catalogResult;

            var manifestResult = LoadPatchManifest(Path.Combine(patchDirectory, "CDPIUI"));
            if (!manifestResult.Success)
                return OperationResultModel<EmptyResult>.FailureResult(manifestResult.Error);
            UpdatePackageManifest manifest = manifestResult.Result!;

            Version currentVersion = new(ApplicationInfo.Version);
            var versionResult = ValidatePatchVersion(currentVersion, manifest.Version);
            if (!versionResult.Success)
                return versionResult;

            var patchesResult = await DownloadRequiredPatches(
                manifest,
                currentVersion,
                patchDirectory,
                downloadWorker);
            if (!patchesResult.Success)
                return OperationResultModel<EmptyResult>.FailureResult(patchesResult.Error);
            List<string> downloadedPatches = patchesResult.Result!;

            FinalizePatch(
                downloadedPatches,
                patchDirectory,
                appItemDirectory);

            return OperationResultModel<EmptyResult>.SuccessResult();
        }
        catch (Exception ex)
        {
            return OperationResultModel<EmptyResult>.FailureResult(HandleException(ex));
        }
        finally
        {
            try
            {
                Directory.Delete(patchesDirectory, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
                // The patch was not unpacked, so there is nothing to clean up.
            }
            catch (Exception ex)
            {
                Basic.Logger.Instance.CreateWarningLog(nameof(ApplicationUpdateService), $"Cannot delete the patches folder {patchesDirectory}: {ex.Message}");
            }
        }
    }

    private async Task UnpackPatch(string archivePath, string patchDirectory) =>
        await ZipService.ExtractZip(archivePath, "/", patchDirectory);

    private OperationResultModel<UpdatePackageManifest> LoadPatchManifest(string layerDirectory)
    {
        try
        {
            return OperationResultModel<UpdatePackageManifest>.SuccessResult(
                UpdatePackageManifest.Load(layerDirectory));
        }
        catch (Exception ex)
        {
            return OperationResultModel<UpdatePackageManifest>.FailureResult(HandleException(ex));
        }
    }

    private OperationResultModel<EmptyResult> ValidatePatchVersion(Version current, Version patchVersion)
    {
        if (current >= patchVersion)
            return OperationResultModel<EmptyResult>.FailureResult(
                HandleException(new NewestVersionAlreadyInstalledException()));
        return OperationResultModel<EmptyResult>.SuccessResult();
    }

    private async Task<OperationResultModel<EmptyResult>> ValidateMainCatalog(string patchDirectory)
    {
        try
        {
            await ValidateCatalog(Path.Combine(patchDirectory, "CDPIUI"));

            return OperationResultModel<EmptyResult>.SuccessResult();
        }
        catch (Exception ex)
        {
            return OperationResultModel<EmptyResult>.FailureResult(HandleException(ex));
        }
    }

    private async Task<OperationResultModel<List<string>>> DownloadRequiredPatches(
        UpdatePackageManifest manifest,
        Version currentVersion,
        string patchDirectory,
        DownloadWorker? downloadWorker)
    {
        if (downloadWorker == null)
            return OperationResultModel<List<string>>
                .FailureResult(HandleException(PrettyErrorCode.SERVER_UNREACHABLE));

        // Validate every signed URL before the first download. The manifest already orders and
        // identifies the dependency catalogs, so no downloaded metadata can reorder the layers.
        PreflightDependencyUrls(manifest.Dependencies.Select(dependency => dependency.Url));
        IReadOnlyList<UpdatePackageDependency> dependencies =
            manifest.GetRequiredDependencies(currentVersion);
        var patches = new List<string>();
        try
        {
            int index = 0;
            foreach (UpdatePackageDependency dependency in dependencies)
            {
                string downloadDir = Path.Combine(patchDirectory, "required", (index++).ToString());

                bool ok = await downloadWorker.DownloadAndExtractAsync(
                    dependency.Url,
                    downloadDir,
                    extractArchive: true,
                    extractSkipFiletypes: [],
                    extractRootFolder: "/",
                    executableFileName: "",
                    filetype: Shared.Basic.Filesystem.FileExtensionTypes.archive);

                if (!ok)
                    return OperationResultModel<List<string>>.UnSuccessResult();

                string layer = Path.Combine(downloadDir, "CDPIUI");
                UpdatePackageManifest.VerifyCatalogIdentity(layer, dependency);
                await ValidateCatalog(layer);

                UpdatePackageManifest requiredManifest = UpdatePackageManifest.Load(layer);
                if (requiredManifest.Version != dependency.Version)
                    throw new InvalidDataException(
                        "A required patch version does not match the signed main manifest.");

                Logger.Instance.CreateInfoLog(
                    nameof(ApplicationUpdateService), $"Required patch {dependency.Version}");
                patches.Add(layer);
            }
        }
        catch (Exception ex)
        {
            return OperationResultModel<List<string>>.FailureResult(HandleException(ex));
        }

        return OperationResultModel<List<string>>.SuccessResult(patches);
    }

    internal static List<string> PreflightDependencyUrls(IEnumerable<string?>? urls)
    {
        var validated = new List<string>();
        foreach (string? url in urls ?? [])
        {
            if (string.IsNullOrWhiteSpace(url))
                continue;

            RequestWorker.RequireHttpsSource(url);
            validated.Add(url);
        }

        return validated;
    }

    private static async Task ValidateCatalog(string dir)
    {
        string catalogPath = Path.Combine(dir, "catalog.cat");
        if (!File.Exists(catalogPath))
            throw new FileNotFoundException("Catalog file not found");

        var catalogCheck = await CertificateCheck.CheckCatalog(catalogPath, dir);
        if (catalogCheck != CatalogCheckResult.Success)
            throw new CatalogInvalid();
    }

    /// <summary>
    /// Packs the required patches in signed manifest order, then the main patch, as separate
    /// layers (layers/0/, layers/1/, ...). Each layer keeps its signed manifest and catalog, so
    /// the elevated tray can authenticate the complete composition before Update.exe applies it.
    /// </summary>
    private void FinalizePatch(List<string> patches, string patchDirectory, string appItemDirectory)
    {
        var layers = new List<string>(patches) { Path.Combine(patchDirectory, "CDPIUI") };

        string finalPatchFile = Path.Combine(appItemDirectory, "patch.cdpipatch");
        if (File.Exists(finalPatchFile))
            File.Delete(finalPatchFile);

        using ZipArchive archive = ZipFile.Open(finalPatchFile, ZipArchiveMode.Create);
        for (int i = 0; i < layers.Count; i++)
        {
            foreach (string file in Directory.EnumerateFiles(layers[i], "*", SearchOption.AllDirectories))
            {
                string relativePath = Path.GetRelativePath(layers[i], file).Replace('\\', '/');
                archive.CreateEntryFromFile(file, $"layers/{i}/{relativePath}");
            }
        }
    }

    private static ErrorModel HandleException(Exception ex)
    {
        var model = ErrorsHelper.Convertor.GetPrettyErrorCode("ERR_APP_UPDATE", ex);
        return new() { ErrorCode = model };
    }
    private static ErrorModel HandleException(PrettyErrorCode errorCode)
    {
        return ErrorModel.OnlyErrorCode($"ERR_STORE_{errorCode}");
    }
}

