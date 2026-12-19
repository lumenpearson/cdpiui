using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Text;
using System.Threading.Tasks;

namespace CDPIUI.Shared.Security;

public enum CatalogVerification
{
    Success,
    NoSignature,
    NotTrustedSignature,
    FilesDoNotMatch,
    Failure
}

/// <summary>
/// Verifies signed file catalogs (catalog.cat) of packages and application updates
/// </summary>
public static class CatalogVerifier
{
    private static readonly TimeSpan FileCheckTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan FileCheckCleanupWait = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Checks the catalog signature and that the files of the directory match the catalog
    /// </summary>
    /// <param name="catalogFile">Catalog file</param>
    /// <param name="directory">Directory the catalog describes</param>
    /// <param name="trustedThumbprints">SHA-1 thumbprints of the certificates allowed to sign catalogs</param>
    /// <param name="filesToSkip">File names that are not compared, in addition to catalog.cat</param>
    public static async Task<CatalogVerification> VerifyAsync(
        string catalogFile,
        string directory,
        IEnumerable<string> trustedThumbprints,
        IEnumerable<string>? filesToSkip = null)
    {
        if (!File.Exists(catalogFile))
            return CatalogVerification.NoSignature;

        string catalogPath = Path.GetFullPath(catalogFile);
        // The membership check opens the catalog by name. Keep the name and bytes stable
        // from the signature read through that check.
        using var parents = ExecutableLease.CreateEmpty();
        using FileStream input = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? parents.OpenReadWithHeldParents(catalogPath)
            : File.OpenRead(catalogPath);
        using var bytes = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
        CatalogVerification signature = VerifySignature(bytes.ReadBytes(checked((int)input.Length)), trustedThumbprints);
        if (signature != CatalogVerification.Success)
            return signature;

        return await VerifyFilesAsync(catalogPath, directory, filesToSkip ?? Enumerable.Empty<string>())
            ? CatalogVerification.Success
            : CatalogVerification.FilesDoNotMatch;
    }

    /// <summary>
    /// Authenticates a catalog in a held archive and checks the exact member handles the caller will publish.
    /// The caller retains every stream and keeps the catalog path stable until verification ends.
    /// </summary>
    public static async Task<CatalogVerification> VerifyHeldFilesAsync(
        string directory,
        IReadOnlyCollection<(string RelativePath, FileStream Stream)> files,
        IEnumerable<string> trustedThumbprints)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return CatalogVerification.Failure;

        const string catalogName = "catalog.cat";
        FileStream? catalog = files.FirstOrDefault(file =>
            string.Equals(file.RelativePath, catalogName, StringComparison.OrdinalIgnoreCase)).Stream;
        if (catalog == null)
            return CatalogVerification.NoSignature;
        if (catalog.Length > 64L * 1024 * 1024)
            return CatalogVerification.Failure;

        catalog.Position = 0;
        using var bytes = new BinaryReader(catalog, Encoding.UTF8, leaveOpen: true);
        CatalogVerification signature = VerifySignature(bytes.ReadBytes(checked((int)catalog.Length)), trustedThumbprints);
        if (signature != CatalogVerification.Success)
            return signature;

        ProcessStartInfo startInfo = CreateCatalogToolStartInfo(
            "$ErrorActionPreference='Stop'; " +
            "$path = $env:CDPIUI_CATALOG; " +
            "$c = Microsoft.PowerShell.Security\\Test-FileCatalog -CatalogFilePath $path " +
            "-Path ([System.Management.Automation.WildcardPattern]::Escape($path)) " +
            "-FilesToSkip ([System.Management.Automation.WildcardPattern]::Escape([IO.Path]::GetFileName($path))) -Detailed; " +
            "'CDPIUI-CATALOG-V1'; $c.HashAlgorithm; " +
            "foreach($e in $c.CatalogItems.GetEnumerator()) { " +
            "[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($e.Key)) + ':' + $e.Value }");
        startInfo.Environment["CDPIUI_CATALOG"] = Path.GetFullPath(Path.Combine(directory, catalogName));
        string? output = await RunCatalogToolAsync(startInfo,
            (stdout, stderr, exited, stop) => CatalogProcessOutput.ReadOutputAsync(
                stdout, stderr, exited, stop, FileCheckTimeout, FileCheckCleanupWait,
                CatalogManifest.MaximumOutputCharacters), failedResult: null).ConfigureAwait(false);
        CatalogManifest? manifest = output == null ? null : CatalogManifest.Parse(output);
        return manifest != null && manifest.Matches(files, catalogName)
            ? CatalogVerification.Success
            : CatalogVerification.FilesDoNotMatch;
    }

    /// <summary>
    /// Checks that the catalog is signed and that every signature is valid and made by a trusted certificate.
    /// The certificates are pinned and self-signed, so the chain is not built.
    /// </summary>
    public static CatalogVerification VerifySignature(byte[] catalog, IEnumerable<string> trustedThumbprints)
    {
        var trusted = new HashSet<string>(
            trustedThumbprints.Select(NormalizeThumbprint), StringComparer.OrdinalIgnoreCase);

        var cms = new SignedCms();
        try
        {
            cms.Decode(catalog);
        }
        catch (CryptographicException)
        {
            return CatalogVerification.NoSignature;
        }

        if (cms.SignerInfos.Count == 0)
            return CatalogVerification.NoSignature;

        foreach (SignerInfo signer in cms.SignerInfos)
        {
            // Only the signer certificate is compared: a certificate merely embedded in the
            // catalog proves nothing about who signed it.
            if (signer.Certificate == null || !trusted.Contains(signer.Certificate.Thumbprint))
                return CatalogVerification.NotTrustedSignature;

            try
            {
                signer.CheckSignature(verifySignatureOnly: true);
            }
            catch (CryptographicException)
            {
                return CatalogVerification.NotTrustedSignature;
            }
        }

        return CatalogVerification.Success;
    }

    private static string EscapeWildcards(string name) =>
        name.Replace("`", "``").Replace("[", "`[").Replace("]", "`]").Replace("*", "`*").Replace("?", "`?");

    private static string NormalizeThumbprint(string thumbprint) =>
        new string(thumbprint.Where(Uri.IsHexDigit).ToArray());

    private static Task<bool> VerifyFilesAsync(string catalogFile, string directory, IEnumerable<string> filesToSkip)
    {
        ProcessStartInfo startInfo = CreateCatalogToolStartInfo(
            "(Microsoft.PowerShell.Security\\Test-FileCatalog -CatalogFilePath $env:CDPIUI_CATALOG -Path $env:CDPIUI_CATALOG_DIRECTORY -FilesToSkip ($env:CDPIUI_CATALOG_SKIP -split '\\|')).ToString()");
        startInfo.Environment["CDPIUI_CATALOG"] = Path.GetFullPath(catalogFile);
        startInfo.Environment["CDPIUI_CATALOG_DIRECTORY"] = Path.GetFullPath(directory);
        // A file name cannot contain "|". Wildcard characters in names are escaped, because
        // -FilesToSkip treats them as patterns.
        startInfo.Environment["CDPIUI_CATALOG_SKIP"] = string.Join("|",
            new[] { "catalog.cat" }.Concat(filesToSkip.Select(EscapeWildcards)));
        return RunCatalogToolAsync(startInfo,
            (stdout, stderr, exited, stop) => CatalogProcessOutput.ReadResultAsync(
                stdout, stderr, exited, stop, FileCheckTimeout, FileCheckCleanupWait), failedResult: false);
    }

    private static ProcessStartInfo CreateCatalogToolStartInfo(string command)
    {
        // A full path: the elevated tray would otherwise also look in its own, possibly writable, directory.
        string powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var startInfo = new ProcessStartInfo(powershell)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // Paths go through the environment, so quotes in them cannot change the command.
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(command);
        // Use modules from the Windows PowerShell installation that runs this command.
        startInfo.Environment["PSModulePath"] = Path.Combine(Path.GetDirectoryName(powershell)!, "Modules");
        return startInfo;
    }

    private static async Task<T> RunCatalogToolAsync<T>(
        ProcessStartInfo startInfo,
        Func<StreamReader, StreamReader, Task, Action, Task<T>> read,
        T failedResult)
    {
        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnExit(object? sender, EventArgs args) => exited.TrySetResult(true);
        process.Exited += OnExit;

        if (!process.Start())
            return failedResult;

        try
        {
            using StreamReader output = process.StandardOutput;
            using StreamReader errors = process.StandardError;
            T result = await read(output, errors, exited.Task, () => StopVerifier(process)).ConfigureAwait(false);
            return process.HasExited && process.ExitCode == 0 ? result : failedResult;
        }
        finally
        {
            process.Exited -= OnExit;
            exited.TrySetCanceled();
        }
    }

    private static void StopVerifier(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill();
        }
        // The process may have exited or may not be stoppable. The check already failed.
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
    }
}
