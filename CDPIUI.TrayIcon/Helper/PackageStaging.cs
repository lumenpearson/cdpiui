using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using CDPIUI.Shared.Basic.Filesystem;
using CDPIUI.Shared.Secrets;
using CDPIUI.Shared.Security;
using CDPIUI.TrayIcon.Helper.Basic;
using Microsoft.Win32.SafeHandles;

namespace CDPIUI.TrayIcon.Helper;

/// <summary>
/// Copies packages that the tray installs elevated out of the user's data directory and checks
/// them there, so the file cannot be replaced between the check and the installation
/// </summary>
public static class PackageStaging
{
    private static string Root => Path.Combine(Utils.GetDataDirectory(), ".staging");

    public static string Stage(string sourcePath) =>
        Stage(sourcePath, PrepareStagingRoot(Utils.GetDataDirectory()), restrictInheritance: false);

    internal static string StageApplicationPatch(string sourcePath, string applicationDirectory, string updaterPath) =>
        Stage(sourcePath, PrepareStagingRoot(applicationDirectory, Environment.ProcessPath, updaterPath),
            restrictInheritance: true);

    private static string PrepareStagingRoot(string applicationDirectory, params string?[] privilegedFiles)
    {
        if (!PrivilegedPathTrust.IsProtectedApplicationDirectory(applicationDirectory, privilegedFiles))
            throw new UnauthorizedAccessException("The update installation path is not protected.");

        string root = Path.Combine(applicationDirectory, ".staging");
        // Check an existing root before creating its children. Earlier installs may have
        // left a writable staging directory in an otherwise protected installation.
        try
        {
            _ = File.GetAttributes(root);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            Directory.CreateDirectory(root);
        }
        if (!PrivilegedPathTrust.IsProtectedApplicationDirectory(root))
            throw new UnauthorizedAccessException("The update staging root is not protected.");

        return root;
    }

    private static string Stage(string sourcePath, string root, bool restrictInheritance)
    {
        string directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        if (restrictInheritance)
        {
            // Install permissions can include inherit-only ACEs. A patch and its extracted
            // verification tree must never inherit new desktop-user write access from them.
            var security = new DirectorySecurity();
            security.SetSecurityDescriptorSddlForm("O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)");
            new DirectoryInfo(directory).Create(security);
        }
        else
        {
            Directory.CreateDirectory(directory);
        }

        string stagedPath = Path.Combine(directory, Path.GetFileName(sourcePath));
        try
        {
            if (!PrivilegedPathTrust.IsProtectedApplicationDirectory(directory))
                throw new UnauthorizedAccessException("The update staging directory is not protected.");

            CopyPackageSource(sourcePath, stagedPath);
            if (!PrivilegedPathTrust.IsProtectedApplicationDirectory(directory, stagedPath))
                throw new UnauthorizedAccessException("The staged update package is not protected.");
            return stagedPath;
        }
        catch
        {
            Release(stagedPath);
            throw;
        }
    }

    internal static void CopyPackageSource(string sourcePath, string stagedPath)
    {
        using var parents = ExecutableLease.CreateEmpty();
        using FileStream source = parents.OpenReadWithHeldParents(Path.GetFullPath(sourcePath));
        using FileStream target = File.Open(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        source.CopyTo(target);
    }

    internal static FileStream OpenForInstallerRead(string stagedPath) =>
        File.Open(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read);

    public static void Release(string stagedPath)
    {
        try
        {
            string? directory = Path.GetDirectoryName(stagedPath);
            if (directory != null && PrivilegedPathTrust.IsProtectedDirectoryTree(directory))
                Directory.Delete(directory, true);
        }
        catch (Exception ex)
        {
            Logger.Instance.CreateWarningLog(nameof(PackageStaging), $"Cannot delete {stagedPath}: {ex.Message}");
        }
    }

    private const string PendingInstallerMarker = ".installer-pending";

    // Create the marker before launch. A Tray restart cannot prove that the old consumer exited.
    internal static void MarkInstallerPending(string stagedPath)
    {
        string marker = Path.Combine(Path.GetDirectoryName(stagedPath)!, PendingInstallerMarker);
        using var created = File.Open(marker, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
    }

    // The application Tray exits for an MSI upgrade. Only the returned MSI client's
    // disappearance can clear its reservation. An empty marker has no known owner.
    internal static void RecordMsiClient(string stagedPath, Process client)
    {
        try
        {
            int pid = client.Id;
            Span<byte> record = stackalloc byte[16];
            "msi-pid:"u8.CopyTo(record);
            BinaryPrimitives.WriteInt32LittleEndian(record[8..], pid);
            BinaryPrimitives.WriteInt32LittleEndian(record[12..], ~pid);
            string marker = Path.Combine(Path.GetDirectoryName(stagedPath)!, PendingInstallerMarker);
            using var stream = File.Open(marker, FileMode.Open, FileAccess.Write, FileShare.None);
            stream.Write(record);
            stream.Flush(flushToDisk: true);
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            // Dispatch already succeeded. Never retry it because tracking failed.
            Logger.Instance.CreateWarningLog(nameof(PackageStaging),
                $"Cannot record the installer client for {stagedPath}: {error.Message}");
        }
    }

    private static bool HasPendingInstaller(string directory)
    {
        string path = Path.Combine(directory, PendingInstallerMarker);
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return true;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }

        using var parents = ExecutableLease.CreateEmpty();
        using FileStream input = parents.OpenReadWithHeldParents(path);
        Span<byte> record = stackalloc byte[16];
        if (input.Length != record.Length)
            return true;
        input.ReadExactly(record);
        int pid = BinaryPrimitives.ReadInt32LittleEndian(record[8..]);
        if (!record[..8].SequenceEqual("msi-pid:"u8) || pid <= 0 ||
            BinaryPrimitives.ReadInt32LittleEndian(record[12..]) != ~pid)
            return true;
        try
        {
            // A reused PID delays cleanup. It cannot authorize early removal.
            using var client = Process.GetProcessById(pid);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return true;
        }
    }

    /// <summary>
    /// Reclaims unused stages with no pending update or installer. An active consumer can hold its archive open.
    /// </summary>
    public static void CleanUp()
    {
        string root = Root;
        if (PrivilegedPathTrust.IsProtectedApplicationDirectory(root))
            CleanUp(root, PrivilegedPathTrust.IsProtectedDirectoryTree);
    }

    internal static void CleanUp(string root, Func<string, bool> isProtectedTree)
    {
        try
        {
            if (!Directory.Exists(root) || File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
                return;

            foreach (string directory in Directory.EnumerateDirectories(root))
            {
                if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _) || !isProtectedTree(directory))
                    continue;

                try
                {
                    // Before the updater opens the archive, the seal marks the pending handoff.
                    // It consumes the seal only after opening the archive without delete sharing.
                    if (!File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint) &&
                        !UpdatePackageSeal.HasPendingHandoff(directory) && !HasPendingInstaller(directory))
                        Directory.Delete(directory, recursive: true);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Logger.Instance.CreateWarningLog(nameof(PackageStaging),
                        $"Cannot remove old package stage {directory}: {exception.Message}");
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Logger.Instance.CreateWarningLog(nameof(PackageStaging), $"Cannot list old package stages: {exception.Message}");
        }
    }

    /// <summary>
    /// Checks all layer catalogs and any signed dependency plan before the held archive can be sealed.
    /// </summary>
    internal static async Task<bool> VerifyUpdatePackageAsync(FileStream stagedPackage)
    {
        string verifyDirectory = Path.Combine(Path.GetDirectoryName(stagedPackage.Name)!, "verify");
        try
        {
            // The catalog can only be checked on extracted files, so the archive is limited first:
            // an unverified package must not fill the disk of the installation volume.
            List<string> layerPrefixes;
            using (var archive = new ZipArchive(stagedPackage, ZipArchiveMode.Read, leaveOpen: true))
            {
                ArchivePaths.EnsureWithinLimits(archive.Entries);
                // Update.exe installs exactly these folders (the same rule is compiled into it),
                // so every file it installs is in a layer whose catalog is checked below.
                layerPrefixes = UpdatePackageLayers.GetPrefixes(archive.Entries.Select(entry => entry.FullName));
                Directory.CreateDirectory(verifyDirectory);
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    string destination = ArchivePaths.GetDestinationOrThrow(verifyDirectory, entry.FullName);
                    ArchivePaths.EnsureNoReparsePoints(verifyDirectory, destination);
                    if (entry.FullName.EndsWith("/", StringComparison.Ordinal))
                    {
                        Directory.CreateDirectory(destination);
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    ArchivePaths.ExtractToFileBounded(entry, destination);
                }
            }

            if (!PrivilegedPathTrust.IsProtectedDirectoryTree(verifyDirectory))
            {
                Logger.Instance.CreateWarningLog(nameof(PackageStaging),
                    "The desktop user can change the extracted update verification files.");
                return false;
            }

            List<string> layers = layerPrefixes
                .Select(prefix => Path.Combine(verifyDirectory, prefix.TrimEnd('/').Replace('/', Path.DirectorySeparatorChar)))
                .ToList();

            if (layers.Count == 0 || !layers.All(Directory.Exists))
                return false;

            using var reader = new UpdatePackageReader(Secret.TrustedCertificates);
            var metadata = new List<UpdateLayerMetadata>();
            foreach (string layer in layers)
                metadata.Add((await reader.ReadAsync(layer)).Metadata);

            // Legacy packages have no version descriptor. Do not require a GUI version for them.
            if (metadata.Any(layer => layer.Manifest != null))
                UpdatePackageManifest.VerifyComposition(metadata, ReadInstalledVersion(Utils.GetDataDirectory()));
            return true;
        }
        catch (Exception ex)
        {
            Logger.Instance.CreateWarningLog(nameof(PackageStaging), $"Cannot verify the update package: {ex.Message}");
            return false;
        }
        finally
        {
            try
            { if (Directory.Exists(verifyDirectory)) Directory.Delete(verifyDirectory, true); }
            catch (Exception ex)
            {
                Logger.Instance.CreateWarningLog(nameof(PackageStaging), $"Cannot delete the verification folder: {ex.Message}");
            }
        }
    }

    internal static Version ReadInstalledVersion(string directory)
    {
        string gui = Path.Combine(directory, "CDPIUI.exe");
        if (!PrivilegedPathTrust.IsProtectedApplicationDirectory(directory, gui))
            throw new UnauthorizedAccessException("The installed application version source is not protected.");
        using var parents = ExecutableLease.CreateEmpty();
        using FileStream heldGui = parents.OpenReadWithHeldParents(gui);
        if (!Version.TryParse(FileVersionInfo.GetVersionInfo(gui).FileVersion, out Version? installed))
            throw new InvalidDataException("Cannot determine the installed application version.");
        return installed;
    }

    /// <summary>
    /// Records the hash of the exact staged package after its catalogs pass verification. The
    /// updater consumes this protected seal before it accepts the package.
    /// </summary>
    internal static bool SealVerifiedUpdatePackage(FileStream stagedPackage)
    {
        try
        {
            UpdatePackageSeal.Create(stagedPackage.Name, stagedPackage);
            if (!PrivilegedPathTrust.IsProtectedApplicationDirectory(
                Path.GetDirectoryName(stagedPackage.Name), stagedPackage.Name, UpdatePackageSeal.GetPath(stagedPackage.Name)))
            {
                Logger.Instance.CreateWarningLog(nameof(PackageStaging),
                    "The desktop user can change the sealed update package or its staging directory.");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            Logger.Instance.CreateWarningLog(nameof(PackageStaging), $"Cannot seal the update package: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Checks that the file has a valid Authenticode signature that chains to a trusted root
    /// </summary>
    public static bool HasValidSignature(string path)
    {
        int result = VerifyTrust(path);
        if (result != 0)
            Logger.Instance.CreateWarningLog(nameof(PackageStaging), $"Signature check of {path} failed: 0x{result:X8}");
        return result == 0;
    }

    /// <summary>
    /// Checks that the file is signed by one of the pinned certificates of the application
    /// (Secret.TrustedCertificates). Those certificates are self-signed, so a chain to an
    /// untrusted root is accepted; a changed file or another signer is not.
    /// </summary>
    public static bool HasPinnedSignature(string path, IEnumerable<string> trustedThumbprints)
    {
        int result = VerifyTrust(path);
        if (result != 0 && result != CERT_E_UNTRUSTEDROOT && result != CERT_E_CHAINING)
        {
            Logger.Instance.CreateWarningLog(nameof(PackageStaging), $"Signature check of {path} failed: 0x{result:X8}");
            return false;
        }

        string? thumbprint;
        try
        {
#pragma warning disable SYSLIB0057 // The signature itself was checked by WinVerifyTrust above.
            using var certificate = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
            thumbprint = certificate.Thumbprint;
        }
        catch (CryptographicException exception)
        {
            Logger.Instance.CreateWarningLog(nameof(PackageStaging), $"Cannot read the signer of {path}: {exception.Message}");
            return false;
        }

        bool pinned = trustedThumbprints.Any(trusted =>
            string.Equals(new string(trusted.Where(Uri.IsHexDigit).ToArray()), thumbprint, StringComparison.OrdinalIgnoreCase));
        if (!pinned)
            Logger.Instance.CreateWarningLog(nameof(PackageStaging), $"{path} is signed by an unknown certificate {thumbprint}");
        return pinned;
    }

    /// <summary>
    /// The signer of the file when its Authenticode signature is valid and chains to a trusted
    /// root, otherwise null: the name in a changed or self-signed file proves nothing.
    /// </summary>
    public static string? GetVerifiedSigner(string path)
    {
        if (VerifyTrust(path) != 0)
            return null;
        try
        {
#pragma warning disable SYSLIB0057 // The signature itself was checked by WinVerifyTrust above.
            using var certificate = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
            return certificate.GetNameInfo(X509NameType.SimpleName, false);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    internal static string? GetVerifiedInstallerSignerSha256(FileStream package)
    {
        SafeFileHandle handle = package.SafeFileHandle;
        bool acquired = false;
        try
        {
            handle.DangerousAddRef(ref acquired);
            int result = VerifyTrust(package.Name, handle.DangerousGetHandle(), readSigner: true, out string? signerSha256);
            if (result != 0)
                Logger.Instance.CreateWarningLog(nameof(PackageStaging), $"Store installer signature check failed: 0x{result:X8}");
            return signerSha256;
        }
        finally
        {
            if (acquired)
                handle.DangerousRelease();
        }
    }

    private static int VerifyTrust(string path) => VerifyTrust(path, IntPtr.Zero, readSigner: false, out _);

    private static int VerifyTrust(string path, IntPtr fileHandle, bool readSigner, out string? signerSha256)
    {
        signerSha256 = null;
        var fileInfo = new WINTRUST_FILE_INFO
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
            pcwszFilePath = path,
            hFile = fileHandle,
        };
        IntPtr fileInfoPointer = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(fileInfo, fileInfoPointer, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = WTD_UI_NONE,
                fdwRevocationChecks = WTD_REVOKE_NONE,
                dwUnionChoice = WTD_CHOICE_FILE,
                pFile = fileInfoPointer,
                dwStateAction = readSigner ? WTD_STATEACTION_VERIFY : WTD_STATEACTION_IGNORE,
            };

            Guid action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
            try
            {
                int result = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
                if (readSigner && result == 0)
                    signerSha256 = ReadVerifiedSignerSha256(data.hWVTStateData);
                return result;
            }
            finally
            {
                if (readSigner)
                {
                    data.dwStateAction = WTD_STATEACTION_CLOSE;
                    _ = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
                }
            }
        }
        finally
        {
            Marshal.DestroyStructure<WINTRUST_FILE_INFO>(fileInfoPointer);
            Marshal.FreeHGlobal(fileInfoPointer);
        }
    }

    private static string? ReadVerifiedSignerSha256(IntPtr state)
    {
        if (state == IntPtr.Zero)
            return null;
        IntPtr provider = WTHelperProvDataFromStateData(state);
        if (provider == IntPtr.Zero)
            return null;

        // Read the leaf for the file signer in this verification. The countersigner is the timestamp signer.
        IntPtr signer = WTHelperGetProvSignerFromChain(provider, 0, false, 0);
        if (signer == IntPtr.Zero || WTHelperGetProvSignerFromChain(provider, 1, false, 0) != IntPtr.Zero)
            return null;
        IntPtr leaf = WTHelperGetProvCertFromChain(signer, 0);
        if (leaf == IntPtr.Zero)
            return null;
        IntPtr certificateContext = Marshal.PtrToStructure<CRYPT_PROVIDER_CERT_HEADER>(leaf).pCert;
        if (certificateContext == IntPtr.Zero)
            return null;

        using var certificate = new X509Certificate2(certificateContext);
        return certificate.GetCertHashString(HashAlgorithmName.SHA256);
    }

    private static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private const uint WTD_UI_NONE = 2;
    private const uint WTD_REVOKE_NONE = 0;
    private const uint WTD_CHOICE_FILE = 1;
    private const uint WTD_STATEACTION_IGNORE = 0;
    private const uint WTD_STATEACTION_VERIFY = 1;
    private const uint WTD_STATEACTION_CLOSE = 2;
    // The signature and the file hash are valid, but the certificate chain ends in an untrusted root.
    private const int CERT_E_UNTRUSTEDROOT = unchecked((int)0x800B0109);
    private const int CERT_E_CHAINING = unchecked((int)0x800B010A);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    // Only the leading members of CRYPT_PROVIDER_CERT are needed while the verification state is open.
    [StructLayout(LayoutKind.Sequential)]
    private struct CRYPT_PROVIDER_CERT_HEADER
    {
        public uint cbStruct;
        public IntPtr pCert;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr hStateData);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr pProvData, uint idxSigner,
        [MarshalAs(UnmanagedType.Bool)] bool fCounterSigner, uint idxCounterSigner);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr pSgnr, uint idxCert);
}
