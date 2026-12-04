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
    private const int MaxPreparedAssets = 32;
    private const int MaxPreparedBytes = 512 * 1024 * 1024;
    private static readonly TimeSpan PreparationTimeout = TimeSpan.FromHours(1);

    private readonly RequestWorker _requestWorker;
    private readonly RequestWorker.ResponseBudget? _componentAssetBudget;
    private readonly string _tempDirectory;
    private readonly LoggerBase? _logger;
    private LoggerBase DownloadLogger => _logger ?? Logger.Instance;

    private readonly CancellationToken _cancellationToken;

    public readonly string OperationId;
    private string? _msiGUID;

    public ErrorModel? LastError { get; private set; }
    internal PreparedAssetPublication PreparedPublication { get; private set; }

    public DownloadWorker(string operationId, CancellationToken cancellationToken, HttpClient? client,
        RequestWorker.ResponseBudget? componentAssetBudget)
        : this(operationId, cancellationToken, Directories.DownloadManagerDirectory,
            new RequestWorker(client), logger: null, componentAssetBudget)
    {
    }

    internal DownloadWorker(
        string operationId, CancellationToken cancellationToken, string tempDirectory, RequestWorker requestWorker,
        LoggerBase? logger, RequestWorker.ResponseBudget? componentAssetBudget = null)
    {
        OperationId = operationId;
        _cancellationToken = cancellationToken;
        _tempDirectory = tempDirectory;
        _requestWorker = requestWorker;
        _componentAssetBudget = componentAssetBudget;
        _logger = logger;
    }

    public event Action<Tuple<string, double>>? DownloadSpeedChanged;
    public event Action<Tuple<string, double>>? ProgressChanged;
    public event Action<Tuple<string, TimeSpan>>? TimeRemainingChanged;
    public event Action<Tuple<string, string>>? StageChanged; // Downloading, Extracting, Completed, ErrorHappens
    public event Action<Tuple<string, string, string>>? ErrorHappens;

    public bool IsRestartNeeded = false;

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

    internal async Task<OperationResultModel<EmptyResult>> PrepareAndApplyComponentAssetsAsync(
        IReadOnlyList<DownloadLinkModel> assets,
        string destinationPath,
        Func<Task<OperationResultModel<EmptyResult>>> beforeApply)
    {
        LastError = null;
        IsRestartNeeded = false;
        PreparedPublication = PreparedAssetPublication.Unchanged;
        var prepared = new List<FileStream>();
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken);
        preparation.CancelAfter(PreparationTimeout);
        try
        {
            if (_componentAssetBudget is not RequestWorker.ResponseBudget limit)
                throw new InvalidOperationException("The update requires a component asset budget.");
            if (assets.Count > MaxPreparedAssets)
                throw new HttpRequestException(HttpRequestError.ConfigurationLimitExceeded,
                    $"The component update exceeds the {MaxPreparedAssets}-asset limit.");

            int remainingBytes = MaxPreparedBytes;
            foreach (DownloadLinkModel asset in assets)
            {
                preparation.Token.ThrowIfCancellationRequested();
                var budget = new RequestWorker.ResponseBudget(Math.Min(limit.MaxBytes, remainingBytes), limit.Timeout);
                FileStream? stream = await PrepareComponentAssetAsync(asset, budget, preparation.Token);
                if (stream == null)
                    return ComponentAssetFailure();

                prepared.Add(stream);
                remainingBytes -= checked((int)stream.Length);
            }

            preparation.CancelAfter(Timeout.InfiniteTimeSpan);
            preparation.Token.ThrowIfCancellationRequested();

            var readiness = await beforeApply();
            if (!readiness.Success)
                return readiness;

            bool restartNeeded = false;
            for (int index = 0; index < assets.Count; index++)
            {
                DownloadLinkModel asset = assets[index];
                FileExtensionTypes type = asset.type.ToEnum(FileExtensionTypes.temp);
                bool extractArchive = FileSystemService.CompressedFileTypes.Contains(type);
                bool removeAfterAction = asset.actions == "remove";
                bool applied = await DownloadAndApplyAsync(asset.link!, destinationPath,
                    extractArchive, extractSkipFiletypes: [],
                    asset.archive_root_folder, asset.target_executable_file, type.ToString(),
                    removeAfterAction, filename: "", expectedSha256: null, prepared[index]);
                if (!applied)
                    return ComponentAssetFailure();

                if (assets.Count == 1 && !extractArchive && !removeAfterAction && !IsInstallerFiletype(type.ToString()))
                    PreparedPublication = PreparedAssetPublication.SingleFileCommitted;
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
            HandleError(new TimeoutException("The component asset preparation exceeded its deadline.", ex));
            return ComponentAssetFailure();
        }
        catch (Exception ex)
        {
            HandleError(ex);
            return ComponentAssetFailure();
        }
        finally
        {
            foreach (FileStream stream in prepared)
                ReleasePreparedAsset(stream);
        }
    }

    private OperationResultModel<EmptyResult> ComponentAssetFailure() =>
        LastError == null
            ? OperationResultModel<EmptyResult>.UnSuccessResult()
            : OperationResultModel<EmptyResult>.FailureResult(LastError);

    private async Task<FileStream?> PrepareComponentAssetAsync(
        DownloadLinkModel asset, RequestWorker.ResponseBudget budget, CancellationToken cancellationToken)
    {
        string path = Path.Combine(_tempDirectory, $"component-asset-{Guid.NewGuid():N}.tmp");
        FileStream? stream = null;
        try
        {
            // Keep the exclusive file open through verification and apply. The handle owns
            // deletion on refusal as well as after successful use.
            if (!await DownloadToTempFileAsync(asset.link!, path, asset.sha256, budget, () =>
                stream ??= new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                    81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose), cancellationToken))
                return null;

            cancellationToken.ThrowIfCancellationRequested();
            if (stream == null)
                throw new InvalidOperationException("The component transfer did not open its staged file.");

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
        List<string> _extractedFiles = [];
        string? tempDestination = null;
        if (prepared == null)
        {
            string tempFileName = FileSystemService.GetNewTempFileName(nameof(DownloadWorker), FileSystemService.GetFileExtension(FileExtensionTypes.temp));
            tempDestination = Path.Combine(_tempDirectory, tempFileName);
        }

        try
        {
            if (tempDestination != null && !await DownloadToTempFileAsync(url, tempDestination, expectedSha256))
                return false;

            _cancellationToken.ThrowIfCancellationRequested();
            if (extractArchive)
            {
                StageChanged?.Invoke(Tuple.Create(OperationId, "Extracting"));
                bool checkCatalog = filetype == FileExtensionTypes.signedZip.ToString();
                if (prepared == null)
                    await ZipService.ExtractZip(tempDestination!, extractRootFolder, destinationPath, extractSkipFiletypes, checkCatalog);
                else
                {
                    PreparedPublication = PreparedAssetPublication.FilesMayHaveChanged;
                    await ZipService.ExtractZip(prepared, extractRootFolder, destinationPath, extractSkipFiletypes, checkCatalog);
                }
            }
            else if (prepared == null)
            {
                _extractedFiles.Add(CopyDownloadedFile(tempDestination!, destinationPath, url, executableFileName, filetype, filename));
            }
            else
            {
                string copiedPath = GetDownloadDestination(destinationPath, url, executableFileName, filetype, filename);
                await CopyPreparedFileAsync(prepared, copiedPath, _extractedFiles, _cancellationToken);
                PreparedPublication = PreparedAssetPublication.FilesMayHaveChanged;
            }

            if (installer)
            {
                // The installer is the file copied above, whose name can come from
                // target_executable_file and not from the URL.
                StageChanged?.Invoke(Tuple.Create(OperationId, "ConnectingToService"));
                if (_extractedFiles.Count == 0)
                    throw new IOException("The installer was not copied.");
                _cancellationToken.ThrowIfCancellationRequested();
                await InstallMsiAsync(_extractedFiles[^1], removeAfterAction);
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
            CleanUp(tempDestination, _extractedFiles, removeOutputs: removeAfterAction || (!success && installer));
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
        RequestWorker.ResponseBudget? preparedBudget = null, Func<Stream>? openDestination = null,
        CancellationToken? preparationToken = null)
    {
        CancellationToken cancellationToken = preparationToken ?? _cancellationToken;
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
            if ((preparedBudget ?? _componentAssetBudget) is RequestWorker.ResponseBudget budget)
            {
                await _requestWorker.DownloadComponentAssetAsync(
                    url, tempDestination, budget, ReportDownloadProgress, cancellationToken, openDestination);
            }
            else
            {
                await _requestWorker.DownloadFileAsync(url, tempDestination, ReportDownloadProgress,
                    cancellationToken: cancellationToken);
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode.HasValue)
        {
            ReportFailure($"ERR_DOWNLOAD_{PrettyErrorCode.UNEXPECTED_STATUS_CODE}_{(int)ex.StatusCode.Value}", "Server Error");
            return false;
        }

        // Verify the downloaded bytes before extracting or installing a pinned file.
        if (expected != null && !(openDestination == null
            ? HasSha256(tempDestination, expected)
            : await MatchesPreparedSha256Async(openDestination(), expected, cancellationToken)))
        {
            DownloadLogger.CreateWarningLog(nameof(DownloadWorker), $"The SHA-256 of {url} does not match the catalogue.");
            ReportFailure("ERR_DOWNLOAD_HASH_MISMATCH", "Hash mismatch");
            return false;
        }
        return true;
    }

    internal static string CopyDownloadedFile(
        string tempDestination,
        string destinationPath,
        string url,
        string? executableFileName,
        string filetype,
        string filename)
    {
        string copiedPath = GetDownloadDestination(destinationPath, url, executableFileName, filetype, filename);
        File.Copy(tempDestination, copiedPath, overwrite: true);
        return copiedPath;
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
    private void CleanUp(string? tempDestination, List<string> copiedFiles, bool removeOutputs)
    {
        try
        { if (tempDestination != null && File.Exists(tempDestination)) File.Delete(tempDestination); }
        catch (Exception ex) { DownloadLogger.CreateWarningLog(nameof(DownloadWorker), $"Cannot remove the temporary file \"{tempDestination}\": {ex.Message}"); }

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

    internal static bool HasSha256(string file, string expectedSha256)
    {
        string? expected = NormalizeSha256(expectedSha256);
        if (expected == null)
            return false;
        using var stream = File.OpenRead(file);
        string actual = Convert.ToHexString(global::System.Security.Cryptography.SHA256.HashData(stream));
        return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> MatchesPreparedSha256Async(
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
