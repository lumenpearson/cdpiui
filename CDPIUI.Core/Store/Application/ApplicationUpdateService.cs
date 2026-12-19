using System.IO.Compression;
using CDPIUI.Core.Basic;
using CDPIUI.Core.Data;
using CDPIUI.Core.JSON;
using CDPIUI.Core.Store.Network;
using CDPIUI.Core.System;
using CDPIUI.Shared;
using CDPIUI.Shared.Basic.Filesystem;
using CDPIUI.Shared.Exceptions;
using CDPIUI.Shared.Models;
using CDPIUI.Shared.PrettyErrorConversionService;
using CDPIUI.Shared.Secrets;

namespace CDPIUI.Core.Store.Application;

internal class ApplicationUpdateService
{
    public async Task<OperationResultModel<EmptyResult>> GetPatchReadyToInstall(
        string filePath,
        DownloadWorker? downloadWorker)
    {
        string appItemDirectory = Path.Combine(Directories.StoreItemsDirectory, SharedConstants.ApplicationStoreId);
        string patchDirectory = Path.Combine(appItemDirectory, "Patches", Guid.NewGuid().ToString("N"));

        try
        {
            await ZipService.ExtractZip(filePath, "/", patchDirectory);
            if (downloadWorker == null)
                return OperationResultModel<EmptyResult>.FailureResult(HandleException(PrettyErrorCode.SERVER_UNREACHABLE));

            using var reader = new UpdatePackageReader(Secret.TrustedCertificates);
            bool prepared = await PrepareAsync(
                patchDirectory, Path.Combine(appItemDirectory, "patch.cdpipatch"), new Version(ApplicationInfo.Version),
                reader, (url, directory) => downloadWorker.DownloadAndExtractAsync(
                    url, directory, extractArchive: true, extractSkipFiletypes: [], extractRootFolder: "/",
                    executableFileName: "", filetype: FileExtensionTypes.archive));
            return prepared
                ? OperationResultModel<EmptyResult>.SuccessResult()
                : OperationResultModel<EmptyResult>.UnSuccessResult();
        }
        catch (Exception ex)
        {
            return OperationResultModel<EmptyResult>.FailureResult(HandleException(ex));
        }
        finally
        {
            try
            {
                Directory.Delete(patchDirectory, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
                // Extraction did not create an operation folder.
            }
            catch (Exception ex)
            {
                Logger.Instance.CreateWarningLog(nameof(ApplicationUpdateService),
                    $"Cannot delete the patch folder {patchDirectory}: {ex.Message}");
            }
        }
    }

    internal static async Task<bool> PrepareAsync(
        string patchDirectory, string finalPatchFile, Version currentVersion, UpdatePackageReader reader,
        Func<string, string, Task<bool>> download)
    {
        UpdatePackageLayer main = await reader.ReadAsync(Path.Combine(patchDirectory, "CDPIUI"));
        UpdatePackageManifest? manifest = main.Metadata.Manifest;
        PatchRequirementsModel? legacy = manifest == null ? ReadLegacyRequirements(patchDirectory) : null;
        Version mainVersion = manifest?.Version ?? new Version(legacy!.version!);
        if (currentVersion >= mainVersion)
            throw new NewestVersionAlreadyInstalledException();

        // A signed plan supplies the complete dependency list. A legacy plan still uses its
        // one-hop URL list and each downloaded patch's own outer version to skip old layers.
        var required = manifest?.GetRequiredDependencies(currentVersion);
        var urls = PreflightDependencyUrls(required == null ? legacy!.patch_urls : required.Select(item => item.Url));
        var selected = new List<(Version Version, UpdatePackageLayer Layer)>();
        for (int index = 0; index < urls.Count; index++)
        {
            string target = Path.Combine(patchDirectory, $"required-{Guid.NewGuid():N}");
            if (!await download(urls[index], target))
                return false;

            Version version;
            if (required == null)
            {
                RejectManifestInLegacyDependency(target);
                version = new Version(ReadLegacyRequirements(target).version!);
                if (version <= currentVersion || version >= mainVersion)
                    continue;
            }
            else
            {
                version = required[index].Version;
            }

            UpdatePackageLayer dependency = await reader.ReadAsync(Path.Combine(target, "CDPIUI"));
            if (required != null)
                dependency.Metadata.RequireDependency(required[index]);
            else if (dependency.Metadata.Manifest != null)
                throw new InvalidDataException("A legacy plan cannot authorize a signed update layer.");
            selected.Add((version, dependency));
        }

        // Sorting is for the legacy format only. Never repair a malformed signed order.
        var layers = (required == null ? selected.OrderBy(item => item.Version).AsEnumerable() : selected)
            .Select(item => item.Layer).Append(main).ToList();
        UpdatePackageManifest.VerifyComposition(layers.Select(layer => layer.Metadata).ToList(), currentVersion);
        Publish(layers, finalPatchFile);
        return true;
    }

    private static void RejectManifestInLegacyDependency(string directory)
    {
        string layer = Path.Combine(directory, "CDPIUI");
        ArchivePaths.EnsureNoReparsePoints(directory, layer);
        try
        {
            // A file or directory at the reserved name rules out legacy parsing, even if an
            // outer version would otherwise skip the layer. Propagate access errors.
            if (Directory.EnumerateFileSystemEntries(layer).Any(path =>
                UpdatePackageManifest.FileName.Equals(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("A legacy plan cannot authorize a signed update layer.");
        }
        catch (DirectoryNotFoundException)
        {
            // Skipped legacy dependencies can have only the outer version document.
        }
    }

    private static PatchRequirementsModel ReadLegacyRequirements(string directory)
    {
        var requirements = JSONConvertor.LoadJson<PatchRequirementsModel>(Path.Combine(directory, "requirements.json"));
        if (requirements == null || !Version.TryParse(requirements.version, out _))
            throw new UnknownFileFormatException();
        return requirements;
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

    // Publish only after all layers and the central directory have been written successfully.
    internal static void Publish(IReadOnlyList<UpdatePackageLayer> layers, string finalPatchFile)
    {
        VerifiedArchiveFilePublication.Write(Path.GetDirectoryName(finalPatchFile)!, finalPatchFile, file =>
        {
            using var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true);
            for (int index = 0; index < layers.Count; index++)
                layers[index].CopyTo(archive, index);
        });
    }

    private static ErrorModel HandleException(Exception ex)
    {
        var model = ErrorsHelper.Convertor.GetPrettyErrorCode("ERR_APP_UPDATE", ex);
        return new() { ErrorCode = model };
    }

    private static ErrorModel HandleException(PrettyErrorCode errorCode) =>
        ErrorModel.OnlyErrorCode($"ERR_STORE_{errorCode}");
}
