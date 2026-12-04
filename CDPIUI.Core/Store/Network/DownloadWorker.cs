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
using CDPIUI.Core.Store.Repository;
using CDPIUI.Core.System;
using CDPIUI.Shared.Basic.Filesystem;
using CDPIUI.Shared.Exceptions;
using CDPIUI.Shared.Extensions;
using CDPIUI.Shared.Logger;
using CDPIUI.Shared.PrettyErrorConversionService;
using static CDPIUI.Core.Basic.ErrorsHelper;
using static CDPIUI.Core.Store.MSI.MsiInstallerService;

namespace CDPIUI.Core.Store.Network;

internal class DownloadWorker : IDisposable
{
    private const long MaxVerifiedArchiveBytes = 64 * 1024 * 1024;
    private readonly RequestWorker _requestWorker;
    private readonly HttpClient? _verifiedArchiveClient;
    private readonly string _tempDirectory;
    private readonly LoggerBase? _logger;
    private LoggerBase DownloadLogger => _logger ?? Logger.Instance;

    private readonly CancellationToken _cancellationToken;

    public readonly string OperationId;
    private string? _msiGUID;

    public ErrorModel? LastError { get; private set; }

    public DownloadWorker(string operationId, CancellationToken cancellationToken, HttpClient? client = null)
        : this(operationId, cancellationToken, Directories.DownloadManagerDirectory, new RequestWorker(client),
            logger: null, verifiedArchiveClient: client)
    {
    }

    internal DownloadWorker(
        string operationId, CancellationToken cancellationToken, string tempDirectory, RequestWorker requestWorker,
        LoggerBase? logger, HttpClient? verifiedArchiveClient = null)
    {
        OperationId = operationId;
        _cancellationToken = cancellationToken;
        _tempDirectory = tempDirectory;
        _requestWorker = requestWorker;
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

    public async Task<bool> DownloadAndExtractAsync(
        string url,
        string destinationPath,
        bool extractArchive = false,
        IEnumerable<string>? extractSkipFiletypes = null,
        string? extractRootFolder = null,
        string? executableFileName = "executableFile",
        string filetype = "",
        bool removeAfterAction = false,
        string filename = "",
        string? expectedSha256 = null
    )
    {
        LastError = null;
        IsRestartNeeded = false;
        bool success = false;
        List<string> _extractedFiles = [];

        string tempFileName = FileSystemService.GetNewTempFileName(nameof(DownloadWorker), FileSystemService.GetFileExtension(FileExtensionTypes.temp));
        string tempDestination = Path.Combine(_tempDirectory, tempFileName);

        try
        {
            if (!await DownloadToTempFileAsync(url, tempDestination, expectedSha256))
                return false;

            _cancellationToken.ThrowIfCancellationRequested();
            if (extractArchive)
            {
                StageChanged?.Invoke(Tuple.Create(OperationId, "Extracting"));
                await ZipService.ExtractZip(tempDestination, extractRootFolder, destinationPath, extractSkipFiletypes, isCatalogCheckRequired: filetype == FileExtensionTypes.signedZip.ToString());
            }
            else
            {
                _extractedFiles.Add(CopyDownloadedFile(tempDestination, destinationPath, url, executableFileName, filetype, filename));
            }

            if (IsInstallerFiletype(filetype))
            {
                // The installer is the file copied above, whose name can come from
                // target_executable_file and not from the URL.
                StageChanged?.Invoke(Tuple.Create(OperationId, "ConnectingToService"));
                if (_extractedFiles.Count == 0)
                    throw new IOException("The installer was not copied.");
                await InstallMsiAsync(_extractedFiles[^1], removeAfterAction);
            }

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
            CleanUp(tempDestination, _extractedFiles, removeOutputs: removeAfterAction || (!success && IsInstallerFiletype(filetype)));
        }
        return success;
    }

    /// <summary>
    /// Downloads <paramref name="url"/> to <paramref name="tempDestination"/>. Returns false, with
    /// the error reported, when the server answers with an error status or the hash does not match.
    /// </summary>
    private async Task<bool> DownloadToTempFileAsync(string url, string tempDestination, string? expectedSha256)
    {
        Directory.CreateDirectory(_tempDirectory);

        StageChanged?.Invoke(Tuple.Create(OperationId, "Downloading"));

        DownloadLogger.CreateDebugLog(nameof(DownloadWorker), $"Uri used: {url}");

        _cancellationToken.ThrowIfCancellationRequested();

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
            await _requestWorker.DownloadFileAsync(url, tempDestination, ReportDownloadProgress,
                cancellationToken: _cancellationToken);
        }
        catch (HttpRequestException ex) when (ex.StatusCode.HasValue)
        {
            ReportFailure($"ERR_DOWNLOAD_{PrettyErrorCode.UNEXPECTED_STATUS_CODE}_{(int)ex.StatusCode.Value}", "Server Error");
            return false;
        }

        // Verify the downloaded bytes before extracting or installing a pinned file.
        if (expected != null && !HasSha256(tempDestination, expected))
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
        string filename
    )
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
        File.Copy(tempDestination, copiedPath, overwrite: true);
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
    private void CleanUp(string tempDestination, List<string> copiedFiles, bool removeOutputs)
    {
        try
        { if (File.Exists(tempDestination)) File.Delete(tempDestination); }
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
