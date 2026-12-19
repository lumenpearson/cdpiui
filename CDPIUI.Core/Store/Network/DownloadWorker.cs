using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CDPIUI.Core.Basic;
using CDPIUI.Core.Data;
using CDPIUI.Core.Store.MSI;
using CDPIUI.Core.Store.Network.Models;
using CDPIUI.Core.Store.Repository;
using CDPIUI.Core.System;
using CDPIUI.Shared.Basic.Filesystem;
using CDPIUI.Shared.Exceptions;
using CDPIUI.Shared.Extensions;
using CDPIUI.Shared.Logger;
using CDPIUI.Shared.Models;
using CDPIUI.Shared.PrettyErrorConversionService;
using static CDPIUI.Core.Basic.ErrorsHelper;
using static CDPIUI.Core.Store.MSI.MsiInstallerService;

namespace CDPIUI.Core.Store.Network;

internal enum PreparedAssetPublication
{
    Unchanged,
    FilesMayHaveChanged,
    SingleFileCommitted,
}

internal class DownloadWorker : IDisposable
{
    private const long MaxVerifiedArchiveBytes = 64 * 1024 * 1024;
    private const int MaxPreparedComponentAssets = 32;
    private const int MaxPreparedComponentBytes = 512 * 1024 * 1024;
    private static readonly TimeSpan ComponentPreparationTimeout = TimeSpan.FromHours(1);

    // Trial limits for each already-emitted install action download phase.
    internal static readonly AssetPreparationLimits ActionAssetPreparationLimits = new(
        MaxAssets: 8, MaxBytes: 64 * 1024 * 1024, Timeout: TimeSpan.FromMinutes(15),
        Transfer: new RequestWorker.ResponseBudget(32 * 1024 * 1024, TimeSpan.FromMinutes(10)));

    internal readonly record struct AssetPreparationLimits(
        int MaxAssets, int MaxBytes, TimeSpan Timeout, RequestWorker.ResponseBudget Transfer);

    private readonly RequestWorker _requestWorker;
    private readonly RequestWorker.ResponseBudget? _componentAssetBudget;
    private readonly HttpClient? _verifiedArchiveClient;
    private readonly string _tempDirectory;
    private readonly LoggerBase? _logger;
    private LoggerBase DownloadLogger => _logger ?? Logger.Instance;

    private readonly CancellationToken _cancellationToken;

    public readonly string OperationId;
    private string? _msiGUID;

    public ErrorModel? LastError { get; private set; }
    internal CancellationToken CallerCancellation => _cancellationToken;
    internal PreparedAssetPublication PreparedPublication { get; private set; }

    public DownloadWorker(string operationId, CancellationToken cancellationToken, HttpClient? client = null,
        RequestWorker.ResponseBudget? componentAssetBudget = null)
        : this(operationId, cancellationToken, Directories.DownloadManagerDirectory, new RequestWorker(client),
            logger: null, componentAssetBudget, verifiedArchiveClient: client)
    {
    }

    internal DownloadWorker(
        string operationId, CancellationToken cancellationToken, string tempDirectory, RequestWorker requestWorker,
        LoggerBase? logger, RequestWorker.ResponseBudget? componentAssetBudget = null,
        HttpClient? verifiedArchiveClient = null)
    {
        OperationId = operationId;
        _cancellationToken = cancellationToken;
        _tempDirectory = tempDirectory;
        _requestWorker = requestWorker;
        _componentAssetBudget = componentAssetBudget;
        _logger = logger;
        _verifiedArchiveClient = verifiedArchiveClient;
    }

    public event Action<Tuple<string, double>>? DownloadSpeedChanged;
    public event Action<Tuple<string, double>>? ProgressChanged;
    public event Action<Tuple<string, TimeSpan>>? TimeRemainingChanged;
    public event Action<Tuple<string, string>>? StageChanged; // Downloading, Extracting, Completed, ErrorHappens
    public event Action<Tuple<string, string, string>>? ErrorHappens;

    public bool IsRestartNeeded = false;

    /// <summary>Verifies and extracts a single pinned Store v2 archive into an empty, caller-owned stage.</summary>
    internal async Task<bool> DownloadVerifiedArchiveAsync(
        StoreV2AssetVerification.AssetPin pin, string stagingDirectory, string? archiveRoot = null)
    {
        LastError = null;
        IsRestartNeeded = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (pin.Slot != "primary" || pin.Size is <= 0 or > MaxVerifiedArchiveBytes || !pin.Url.IsAbsoluteUri ||
                !pin.Url.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Expected one pinned Store v2 ZIP archive up to 64 MiB.");
            }

            ArchivePaths.EnsureNoReparsePoints(stagingDirectory, stagingDirectory);
            if (Directory.EnumerateFileSystemEntries(stagingDirectory).Any())
                throw new InvalidDataException("The Store v2 installation stage must be empty.");

            StageChanged?.Invoke(Tuple.Create(OperationId, "Downloading"));
            Directory.CreateDirectory(_tempDirectory);
            using var archive = new FileStream(Path.Combine(_tempDirectory, Path.GetRandomFileName()),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            using HttpClient? ownedClient = _verifiedArchiveClient is null ? StoreV2AssetVerification.CreateHttpClient() : null;
            await StoreV2AssetVerification.DownloadVerifiedAsync(_verifiedArchiveClient ?? ownedClient!, pin,
                archive, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();

            archive.Position = 0;
            StageChanged?.Invoke(Tuple.Create(OperationId, "Extracting"));
            await ZipService.ExtractVerifiedZipAsync(archive, archiveRoot, stagingDirectory, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            StageChanged?.Invoke(Tuple.Create(OperationId, "Completed"));
            return true;
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
        {
            // User cancellation is not a download failure.
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            ReportFailure("ERR_DOWNLOAD_TIMEOUT", "The Store v2 download and extraction exceeded two minutes.");
        }
        catch (Exception exception)
        {
            ReportFailure(Convertor.GetPrettyErrorCodeWithoutLogging("ERR_NET_DOWNLOAD", exception),
                exception.Message);
        }
        return false;
    }

    public Task<bool> DownloadAndExtractAsync(
        string url,
        string destinationPath,
        bool extractArchive = false,
        IEnumerable<string>? extractSkipFiletypes = null,
        string? extractRootFolder = null,
        string? executableFileName = "executableFile",
        string filetype = "",
        bool removeAfterAction = false,
        string filename = "",
        string? expectedSha256 = null) =>
        DownloadAndApplyAsync(url, destinationPath, extractArchive, extractSkipFiletypes, extractRootFolder,
            executableFileName, filetype, removeAfterAction, filename, expectedSha256, prepared: null);

    internal Task<OperationResultModel<EmptyResult>> PrepareAndApplyComponentAssetsAsync(
        IReadOnlyList<DownloadLinkModel> assets,
        string destinationPath,
        Func<Task<OperationResultModel<EmptyResult>>> beforeApply) =>
        PrepareAndApplyAssetsAsync(assets,
            _componentAssetBudget is RequestWorker.ResponseBudget transfer
                ? new AssetPreparationLimits(MaxPreparedComponentAssets, MaxPreparedComponentBytes, ComponentPreparationTimeout, transfer)
                : null,
            "The component update",
            async (asset, stream) =>
            {
                FileExtensionTypes type = asset.type.ToEnum(FileExtensionTypes.temp);
                string filetype = type.ToString();
                bool extractArchive = FileSystemService.CompressedFileTypes.Contains(type);
                bool removeAfterAction = asset.actions == "remove";
                bool applied = await DownloadAndApplyAsync(asset.link!, destinationPath, extractArchive, extractSkipFiletypes: [],
                    asset.archive_root_folder, asset.target_executable_file, filetype,
                    removeAfterAction, filename: "", expectedSha256: null, prepared: stream);

                if (applied && assets.Count == 1 && !extractArchive && !removeAfterAction && !IsInstallerFiletype(filetype))
                    PreparedPublication = PreparedAssetPublication.SingleFileCommitted;
                return applied;
            },
            beforeApply);

    internal async Task<bool> PrepareAndApplyActionAssetsAsync(
        IReadOnlyList<DownloadLinkModel> assets, string destinationPath, AssetPreparationLimits limits)
    {
        var result = await PrepareAndApplyAssetsAsync(assets, limits, "The install action download phase",
            (asset, stream) => DownloadAndApplyAsync(asset.link!, destinationPath,
                extractArchive: string.Equals(asset.type, ".zip", StringComparison.OrdinalIgnoreCase),
                extractSkipFiletypes: null, extractRootFolder: null, executableFileName: string.Empty,
                filetype: asset.type!, removeAfterAction: false, filename: asset.target_executable_file!,
                expectedSha256: null, prepared: stream));
        return result.Success;
    }

    private async Task<OperationResultModel<EmptyResult>> PrepareAndApplyAssetsAsync(
        IReadOnlyList<DownloadLinkModel> assets,
        AssetPreparationLimits? limits,
        string operation,
        Func<DownloadLinkModel, Stream, Task<bool>> apply,
        Func<Task<OperationResultModel<EmptyResult>>>? beforeApply = null)
    {
        LastError = null;
        IsRestartNeeded = false;
        PreparedPublication = PreparedAssetPublication.Unchanged;
        var prepared = new List<FileStream>();
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken);
        try
        {
            preparation.Token.ThrowIfCancellationRequested();
            if (limits is not AssetPreparationLimits limit)
                throw new InvalidOperationException($"{operation} requires an asset budget.");
            if (assets.Count > limit.MaxAssets)
                throw new HttpRequestException(HttpRequestError.ConfigurationLimitExceeded,
                    $"{operation} exceeds the {limit.MaxAssets}-asset limit.");

            preparation.CancelAfter(limit.Timeout);
            int remainingBytes = limit.MaxBytes;
            foreach (DownloadLinkModel asset in assets)
            {
                preparation.Token.ThrowIfCancellationRequested();
                var budget = new RequestWorker.ResponseBudget(Math.Min(limit.Transfer.MaxBytes, remainingBytes), limit.Transfer.Timeout);
                FileStream? stream = await PrepareAssetAsync(asset.link!, asset.sha256, budget, preparation.Token);
                if (stream == null)
                    return PreparationFailure();

                prepared.Add(stream);
                remainingBytes -= checked((int)stream.Length);
            }

            preparation.CancelAfter(Timeout.InfiniteTimeSpan);
            preparation.Token.ThrowIfCancellationRequested();

            if (beforeApply != null)
            {
                var readiness = await beforeApply();
                if (!readiness.Success)
                    return readiness;
            }

            bool restartNeeded = false;
            for (int index = 0; index < assets.Count; index++)
            {
                if (!await apply(assets[index], prepared[index]))
                    return PreparationFailure();

                restartNeeded |= IsRestartNeeded;
            }

            IsRestartNeeded = restartNeeded;
            return OperationResultModel<EmptyResult>.SuccessResult();
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
        {
            return OperationResultModel<EmptyResult>.UnSuccessResult();
        }
        catch (OperationCanceledException ex) when (preparation.IsCancellationRequested)
        {
            HandleError(new TimeoutException($"{operation} exceeded its preparation deadline.", ex));
            return PreparationFailure();
        }
        catch (Exception ex)
        {
            HandleError(ex);
            return PreparationFailure();
        }
        finally
        {
            foreach (FileStream stream in prepared)
                ReleasePreparedAsset(stream);
        }
    }

    private OperationResultModel<EmptyResult> PreparationFailure() =>
        LastError == null
            ? OperationResultModel<EmptyResult>.UnSuccessResult()
            : OperationResultModel<EmptyResult>.FailureResult(LastError);

    private async Task<FileStream?> PrepareAssetAsync(
        string url, string? expectedSha256, RequestWorker.ResponseBudget? budget, CancellationToken cancellationToken)
    {
        string path = Path.Combine(_tempDirectory, $"store-asset-{Guid.NewGuid():N}.tmp");
        FileStream? stream = null;
        try
        {
            // Keep the exclusive file open through verification and apply. The handle owns
            // deletion on refusal as well as after successful use.
            if (!await DownloadToTempFileAsync(url, path, expectedSha256, budget, () =>
                stream ??= new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                    81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose), cancellationToken))
                return null;

            cancellationToken.ThrowIfCancellationRequested();
            if (stream == null)
                throw new InvalidOperationException("The asset transfer did not open its staged file.");

            stream.Position = 0;
            FileStream prepared = stream;
            stream = null;
            return prepared;
        }
        finally
        {
            if (stream != null)
                ReleasePreparedAsset(stream);
        }
    }

    private void ReleasePreparedAsset(FileStream stream)
    {
        try
        {
            stream.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DownloadLogger.CreateWarningLog(nameof(DownloadWorker), $"Cannot release a prepared component asset: {ex.Message}");
        }
    }

    private async Task<bool> DownloadAndApplyAsync(
        string url,
        string destinationPath,
        bool extractArchive,
        IEnumerable<string>? extractSkipFiletypes,
        string? extractRootFolder,
        string? executableFileName,
        string filetype,
        bool removeAfterAction,
        string filename,
        string? expectedSha256,
        Stream? prepared)
    {
        LastError = null;
        IsRestartNeeded = false;
        bool success = false;
        bool installer = IsInstallerFiletype(filetype);
        List<string> copiedFiles = [];
        FileStream? ownedStage = null;

        try
        {
            Stream? source = prepared ?? (ownedStage = await PrepareAssetAsync(
                url, expectedSha256, _componentAssetBudget, _cancellationToken));
            if (source == null)
                return false;

            _cancellationToken.ThrowIfCancellationRequested();
            if (extractArchive)
            {
                StageChanged?.Invoke(Tuple.Create(OperationId, "Extracting"));
                bool checkCatalog = filetype == FileExtensionTypes.signedZip.ToString();
                if (prepared != null)
                    PreparedPublication = PreparedAssetPublication.FilesMayHaveChanged;
                await ZipService.ExtractZip(source, extractRootFolder, destinationPath, extractSkipFiletypes, checkCatalog);
            }
            else
            {
                string copiedPath = GetDownloadDestination(destinationPath, url, executableFileName, filetype, filename);
                await CopyPreparedFileAsync(source, copiedPath, copiedFiles, _cancellationToken);
                if (prepared != null)
                    PreparedPublication = PreparedAssetPublication.FilesMayHaveChanged;
            }

            if (installer)
            {
                // The installer is the file copied above, whose name can come from
                // target_executable_file and not from the URL.
                StageChanged?.Invoke(Tuple.Create(OperationId, "ConnectingToService"));
                if (copiedFiles.Count == 0)
                    throw new IOException("The installer was not copied.");
                _cancellationToken.ThrowIfCancellationRequested();
                await InstallMsiAsync(copiedFiles[^1], removeAfterAction);
            }

            // A retained prepared file has already committed. Cancellation can still stop the next asset.
            if (prepared == null || extractArchive || installer || removeAfterAction)
                _cancellationToken.ThrowIfCancellationRequested();
            StageChanged?.Invoke(Tuple.Create(OperationId, "Completed"));
            success = true;
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
        {
            // Cancellation is a user action, not a download failure.
        }
        catch (Exception ex)
        {
            HandleError(ex);
        }
        finally
        {
            if (ownedStage != null)
                ReleasePreparedAsset(ownedStage);
            CleanUpCopiedFiles(copiedFiles, removeOutputs: removeAfterAction || (!success && installer));
        }
        return success;
    }

    internal static async Task CopyPreparedFileAsync(
        Stream prepared, string destination, List<string> copiedFiles, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string directory = Path.GetDirectoryName(destination)!;
        string temporary = Path.Combine(directory, $".store-asset-{Guid.NewGuid():N}.tmp");
        bool ownsTemporary = false;
        try
        {
            ArchivePaths.EnsureNoReparsePoints(directory, temporary);
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                ownsTemporary = true;
                await prepared.CopyToAsync(output, cancellationToken);
            }

            ArchivePaths.EnsureNoReparsePoints(directory, destination);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
            ownsTemporary = false;
            copiedFiles.Add(destination);
        }
        finally
        {
            if (ownsTemporary)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.Instance.CreateWarningLog(nameof(DownloadWorker), $"Cannot remove a prepared file stage: {ex.Message}");
                }
            }
        }
    }

    /// <summary>
    /// Downloads <paramref name="url"/> to <paramref name="tempDestination"/>. Returns false, with
    /// the error reported, when the server answers with an error status or the hash does not match.
    /// </summary>
    private async Task<bool> DownloadToTempFileAsync(string url, string tempDestination, string? expectedSha256,
        RequestWorker.ResponseBudget? budget, Func<Stream> openDestination, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_tempDirectory);

        StageChanged?.Invoke(Tuple.Create(OperationId, "Downloading"));

        DownloadLogger.CreateDebugLog(nameof(DownloadWorker), $"Uri used: {url}");

        cancellationToken.ThrowIfCancellationRequested();

        string? expected = null;
        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            expected = NormalizeSha256(expectedSha256);
            if (expected == null)
            {
                DownloadLogger.CreateWarningLog(nameof(DownloadWorker), $"The catalogue gives {url} a SHA-256 in an invalid format: \"{expectedSha256}\". Expected 64 hexadecimal characters, optionally after \"sha256:\".");
                ReportFailure("ERR_DOWNLOAD_HASH_MISMATCH", "Invalid hash format");
                return false;
            }
        }

        try
        {
            if (budget is RequestWorker.ResponseBudget componentBudget)
            {
                await _requestWorker.DownloadComponentAssetAsync(
                    url, tempDestination, componentBudget, openDestination, ReportDownloadProgress, cancellationToken);
            }
            else
            {
                await _requestWorker.DownloadFileAsync(url, tempDestination, openDestination, ReportDownloadProgress,
                    cancellationToken);
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode.HasValue)
        {
            ReportFailure($"ERR_DOWNLOAD_{PrettyErrorCode.UNEXPECTED_STATUS_CODE}_{(int)ex.StatusCode.Value}", "Server Error");
            return false;
        }

        // Verify the downloaded bytes before extracting or installing a pinned file.
        if (expected != null && !await MatchesPreparedSha256Async(openDestination(), expected, cancellationToken))
        {
            DownloadLogger.CreateWarningLog(nameof(DownloadWorker), $"The SHA-256 of {url} does not match the catalogue.");
            ReportFailure("ERR_DOWNLOAD_HASH_MISMATCH", "Hash mismatch");
            return false;
        }
        return true;
    }

    private static string GetDownloadDestination(
        string destinationPath, string url, string? executableFileName, string filetype, string filename)
    {
        var enFiletype = filetype.ToEnum<FileExtensionTypes>(FileExtensionTypes.none);
        string extension = enFiletype == FileExtensionTypes.none ? filetype : FileSystemService.GetFileExtension(enFiletype);

        string outputName;
        if (!string.IsNullOrEmpty(executableFileName))
        {
            // target_executable_file comes from the catalogue: "..\..\x" wrote the
            // download outside the item folder.
            if (!IsPlainFileName(executableFileName))
                throw new InvalidDataException($"Invalid target file name: {executableFileName}");
            outputName = executableFileName + extension;
        }
        else
        {
            string exeName = string.IsNullOrEmpty(filename) ? GetFileNameFromUri(url) : filename;
            if (string.IsNullOrEmpty(exeName))
                throw new IOException();

            outputName = exeName + extension;
        }

        if (!IsPlainFileName(outputName))
            throw new InvalidDataException($"Invalid download file name: {outputName}");

        string copiedPath = Path.GetFullPath(Path.Combine(destinationPath, outputName));
        ArchivePaths.EnsureNoReparsePoints(destinationPath, copiedPath);
        return copiedPath;
    }

    private async Task InstallMsiAsync(string msiPath, bool removeAfterAction)
    {
        _msiGUID = Guid.NewGuid().ToString();
        MsiInstallerService msiInstallerHelper = new(_msiGUID, msiPath);
        msiInstallerHelper.callbackAction += HandleMsiInstallerMessage;
        MsiCallback callback = await msiInstallerHelper.Run(_cancellationToken);
        msiInstallerHelper.callbackAction -= HandleMsiInstallerMessage;

        DownloadLogger.CreateDebugLog(nameof(DownloadWorker), "TRY");

        if (callback.State == MsiState.ExceptionHappens)
        {
            throw new MsiInstallException("MSI_UNKNOWN");
        }
        else if (callback.State == MsiState.CompleteRestartRequest)
        {
            IsRestartNeeded = true;
        }

        if (removeAfterAction)
        {
            File.Delete(msiPath);
        }
    }

    private static bool IsInstallerFiletype(string filetype) =>
        filetype == FileExtensionTypes.msi.ToString() || filetype == FileExtensionTypes.elmsi.ToString();

    /// <param name="removeOutputs">
    /// An installer copied from this download is removed again when it failed to install
    /// only; other files may have replaced the files of the installed version and
    /// stay. Archives of signed packs are checked in a separate folder by ZipService and
    /// never reach the destination unchecked.
    /// </param>
    private void CleanUpCopiedFiles(List<string> copiedFiles, bool removeOutputs)
    {
        if (!removeOutputs)
            return;

        foreach (var file in copiedFiles)
        {
            try
            { if (File.Exists(file)) File.Delete(file); }
            catch (Exception ex) { DownloadLogger.CreateWarningLog(nameof(DownloadWorker), $"Cannot remove \"{file}\": {ex.Message}"); }
        }
    }

    public async Task<bool> DownloadAndExtractAsync(
        string url,
        string destinationPath,
        bool extractArchive = false,
        IEnumerable<string>? extractSkipFiletypes = null,
        string? extractRootFolder = null,
        string? executableFileName = "executableFile",
        FileExtensionTypes filetype = FileExtensionTypes.temp,
        bool removeAfterAction = false,
        string filename = "",
        string? expectedSha256 = null
    )
    {
        return await DownloadAndExtractAsync(url, destinationPath, extractArchive, extractSkipFiletypes, extractRootFolder, executableFileName, filetype.ToString(), removeAfterAction, filename, expectedSha256);
    }

    internal static bool IsPlainFileName(string name) =>
        !string.IsNullOrWhiteSpace(name) &&
        name == Path.GetFileName(name) &&
        name != "." && name != ".." &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        !name.Contains('\\') && !name.Contains('/');

    /// <summary>
    /// The 64 hexadecimal characters of a catalogue hash, or null for any other format.
    /// Whitespace (groups such as "BA7816BF 8F01CFEA ...") and a "sha256:" prefix are allowed;
    /// any other character makes the value invalid, so a typo is reported as such instead of
    /// as a mismatch.
    /// </summary>
    internal static string? NormalizeSha256(string value)
    {
        string hash = value.Trim();
        if (hash.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            hash = hash.Substring("sha256:".Length);
        hash = new string(hash.Where(character => !char.IsWhiteSpace(character)).ToArray());
        return hash.Length == 64 && hash.All(Uri.IsHexDigit) ? hash : null;
    }

    internal static async Task<bool> MatchesPreparedSha256Async(
        Stream stream, string expected, CancellationToken cancellationToken)
    {
        stream.Position = 0;
        byte[] digest = await global::System.Security.Cryptography.SHA256.HashDataAsync(stream, cancellationToken);
        return string.Equals(Convert.ToHexString(digest), expected, StringComparison.OrdinalIgnoreCase);
    }

    private void ReportDownloadProgress(long totalRead, long totalBytes, TimeSpan elapsed)
    {
        var speed = totalRead / elapsed.TotalSeconds;
        DownloadSpeedChanged?.Invoke(Tuple.Create(OperationId, speed));

        if (totalBytes != -1)
        {
            var progress = (double)totalRead / totalBytes * 100;
            ProgressChanged?.Invoke(Tuple.Create(OperationId, progress));

            var timeRemaining = TimeSpan.FromSeconds((totalBytes - totalRead) / speed);
            TimeRemainingChanged?.Invoke(Tuple.Create(OperationId, timeRemaining));
        }
    }




    public void HandleMsiInstallerMessage(MsiCallback callback)
    {
        if (_msiGUID == callback.operationId)
        {
            StageChanged?.Invoke(Tuple.Create(OperationId, callback.State.ToString()));
        }
    }

    private static string GetFileNameFromUri(string _uri)
    {
        var uri = new Uri(_uri);

        string path = uri.AbsolutePath.TrimEnd('/');
        string fileName = Path.GetFileNameWithoutExtension(path);
        return fileName;
    }

    private void HandleError(Exception ex)
    {
        StageChanged?.Invoke(Tuple.Create(OperationId, "ErrorHappens"));
        string errorCode = _logger == null
            ? Convertor.GetPrettyErrorCode("ERR_NET_DOWNLOAD", ex)
            : Convertor.GetPrettyErrorCodeWithoutLogging("ERR_NET_DOWNLOAD", ex);
        ErrorHappens?.Invoke(Tuple.Create(OperationId, errorCode, $"{ex}"));
        LastError = ErrorModel.OnlyErrorCode(errorCode);
    }

    private void ReportFailure(string errorCode, string message)
    {
        StageChanged?.Invoke(Tuple.Create(OperationId, "ErrorHappens"));
        ErrorHappens?.Invoke(Tuple.Create(OperationId, errorCode, message));
        LastError = ErrorModel.OnlyErrorCode(errorCode);
    }
    public void Dispose()
    {
        _requestWorker.Dispose();
    }
}
