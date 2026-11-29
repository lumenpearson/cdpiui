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

    private static async Task<bool> VerifyFilesAsync(string catalogFile, string directory, IEnumerable<string> filesToSkip)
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
        startInfo.ArgumentList.Add(
            "(Microsoft.PowerShell.Security\\Test-FileCatalog -CatalogFilePath $env:CDPIUI_CATALOG -Path $env:CDPIUI_CATALOG_DIRECTORY -FilesToSkip ($env:CDPIUI_CATALOG_SKIP -split '\\|')).ToString()");
        // Use modules from the Windows PowerShell installation that runs this command.
        startInfo.Environment["PSModulePath"] = Path.Combine(Path.GetDirectoryName(powershell)!, "Modules");
        startInfo.Environment["CDPIUI_CATALOG"] = Path.GetFullPath(catalogFile);
        startInfo.Environment["CDPIUI_CATALOG_DIRECTORY"] = Path.GetFullPath(directory);
        // A file name cannot contain "|". Wildcard characters in names are escaped, because
        // -FilesToSkip treats them as patterns.
        startInfo.Environment["CDPIUI_CATALOG_SKIP"] = string.Join("|",
            new[] { "catalog.cat" }.Concat(filesToSkip.Select(EscapeWildcards)));

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnExit(object? sender, EventArgs args) => exited.TrySetResult(true);
        process.Exited += OnExit;

        if (!process.Start())
            return false;

        try
        {
            using StreamReader output = process.StandardOutput;
            using StreamReader errors = process.StandardError;
            return await CatalogProcessOutput.ReadResultAsync(
                output, errors, exited.Task, () => StopVerifier(process),
                FileCheckTimeout, FileCheckCleanupWait).ConfigureAwait(false);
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
