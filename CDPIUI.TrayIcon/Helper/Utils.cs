using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using CDPIUI.Shared;
using CDPIUI.Shared.Pipe.Models;
using CDPIUI.Shared.Secrets;
using CDPIUI.Shared.Security;
using CDPIUI.TrayIcon.Helper.Basic;
using Microsoft.Win32;

namespace CDPIUI.TrayIcon.Helper;

public class Utils
{
    public static Assembly Assembly = Assembly.GetExecutingAssembly();

    // Captured on the UI thread at startup.
    public static SynchronizationContext? UiContext { get; set; }

    // Application.Exit must run on the UI thread; pipe commands run on pool threads.
    public static void ExitApplication()
    {
        var context = UiContext;
        if (context != null && SynchronizationContext.Current != context)
            context.Post(_ => Application.Exit(), null);
        else
            Application.Exit();
    }

    public static string GetDataDirectory()
    {
        try
        {
            var procPath = Environment.ProcessPath;
            return Path.GetDirectoryName(procPath)!;
        }
        catch
        {
            return "";
        }
    }

    // The MSI writes its install folder here (NewSetup/Product.wxs); the GUI uses the same check.
    public static bool IsInstalledByMsi()
    {
        try
        {
            return ReadRegisteredMsiDirectory() is string location &&
                string.Equals(Path.GetFullPath(location).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? ReadRegisteredMsiDirectory()
    {
        using RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using RegistryKey? key = machine.OpenSubKey(@"Software\Storik4\CDPI UI");
        return key?.GetValue("InstallLocation") switch
        {
            null => null,
            string path when !string.IsNullOrWhiteSpace(path) => path,
            _ => throw new InvalidDataException("The registered MSI directory is invalid."),
        };
    }

    public static string GetSettingsFile()
    {
        string filePath = Path.Combine(GetDataDirectory(), "Settings", "Settings.xml");

        if (File.Exists(filePath))
        {
            return filePath;
        }
        else
        {
            // The UI keeps its settings in the profile of the desktop user, which differs from
            // the tray profile when the tray was elevated with another administrator account.
            string? desktopUserFolder = TrustedPaths.GetDesktopUserDataDirectory();
            if (desktopUserFolder != null)
            {
                string desktopUserFile = Path.Combine(desktopUserFolder, "Settings", "Settings.xml");
                if (File.Exists(desktopUserFile))
                    return desktopUserFile;
            }

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var targetFolder = Path.Combine(localAppData, "CDPIUI");
            string localAppDataFile = Path.Combine(targetFolder, "Settings", "Settings.xml");

            if (File.Exists(localAppDataFile))
            {
                return localAppDataFile;
            }

            // No settings yet. An MSI installation keeps the GUI settings in the profile of the
            // desktop user; a file created next to the tray would later win over them.
            if (desktopUserFolder != null && IsInstalledByMsi())
                return Path.Combine(desktopUserFolder, "Settings", "Settings.xml");

            return filePath;
        }
    }

    public static async Task StartUpdate(string targetFile)
    {
        if (!TrustedPaths.IsAllowed(targetFile, "application update"))
        {
            NotifyHelper.ShowMessage("CDPI UI", LocaleHelper.GetLocaleString("UpdateFailure"), "UPDATE:OPEN_LOG");
            return;
        }

        if (!string.Equals(Path.GetExtension(targetFile), ".msi", StringComparison.OrdinalIgnoreCase))
        {
            if (!await TryStartApplicationPatch(targetFile))
                NotifyHelper.ShowMessage("CDPI UI", LocaleHelper.GetLocaleString("UpdateFailure"), "UPDATE:OPEN_LOG");
            return;
        }

        if (!PrivilegedPathTrust.IsProtectedApplicationDirectory(GetDataDirectory(), Environment.ProcessPath))
        {
            Logger.Instance.CreateErrorLog(nameof(Utils), "Cannot start the update because the elevated application path is not protected.");
            NotifyHelper.ShowMessage("CDPI UI", LocaleHelper.GetLocaleString("UpdateFailure"), "UPDATE:OPEN_LOG");
            return;
        }

        // The installer runs from the checked copy in the protected staging directory.
        string stagedFile;
        try
        {
            stagedFile = PackageStaging.Stage(targetFile);
        }
        catch (Exception ex)
        {
            Logger.Instance.CreateErrorLog(nameof(Utils), $"Cannot copy the update package: {ex.Message}");
            NotifyHelper.ShowMessage("CDPI UI", LocaleHelper.GetLocaleString("UpdateFailure"), "UPDATE:OPEN_LOG");
            return;
        }

        bool started;
        try
        {
            started = await UpdatePackageHandoff.TryLaunchVerifiedAsync(stagedFile,
                path => Task.FromResult(PackageStaging.HasPinnedSignature(path, Secret.TrustedCertificates)),
                path => RunHelper.Run(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), $"/i \"{path}\" /qn+"),
                PackageStaging.Release);
        }
        catch (Exception ex)
        {
            Logger.Instance.CreateErrorLog(nameof(Utils), $"Cannot verify or start the staged update {stagedFile}: {ex.Message}");
            NotifyHelper.ShowMessage("CDPI UI", LocaleHelper.GetLocaleString("UpdateFailure"), "UPDATE:OPEN_LOG");
            return;
        }

        if (!started)
        {
            Logger.Instance.CreateErrorLog(nameof(Utils), "The staged update failed verification or the update process did not start.");
            NotifyHelper.ShowMessage("CDPI UI", LocaleHelper.GetLocaleString("UpdateFailure"), "UPDATE:OPEN_LOG");
            return;
        }

        _ = PipeHelper.SendApplicationPacket(ApplicationMessageIds.CloseApplicationUI);
        NotifyHelper.Instance.Dispose();
        ExitApplication();
    }

    private static async Task<bool> TryStartApplicationPatch(string targetFile)
    {
        try
        {
            string applicationDirectory = GetDataDirectory();
            string updaterPath = Path.Combine(applicationDirectory, ApplicationUpdateLaunchPolicy.UpdaterFileName);
            string stagedFile = PackageStaging.StageApplicationPatch(targetFile, applicationDirectory, updaterPath);

            // The outer lease keeps the path fixed through launch. Seal the same stream we verified.
            bool started = await UpdatePackageHandoff.TryLaunchVerifiedAsync(stagedFile,
                async path =>
                {
                    using FileStream archive = PackageStaging.OpenForInstallerRead(path);
                    return await PackageStaging.VerifyUpdatePackageAsync(archive) &&
                        PackageStaging.SealVerifiedUpdatePackage(archive);
                },
                path => RunHelper.Run(updaterPath,
                    $"--directory-to-zip \"{path}\" --destination-directory \"{applicationDirectory}\" --language {LocaleHelper.GetLanguage()}"),
                PackageStaging.Release);
            if (!started)
                Logger.Instance.CreateErrorLog(nameof(Utils), "The application patch failed verification or the updater did not start.");
            return started;
        }
        catch (Exception ex)
        {
            Logger.Instance.CreateErrorLog(nameof(Utils), $"Cannot prepare or start the application patch: {ex.Message}");
            return false;
        }
    }

    public static Bitmap? GetBitmapFromResourses(string resourseKey)
    {
        var resource = Utils.Assembly.GetManifestResourceStream(resourseKey);
        if (resource != null)
        {
            return new Bitmap(resource);
        }
        return null;
    }

    public static float GetScalingFactorForMainDisplay()
    {
        var currentDPI = Int32.Parse((string?)Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\ThemeManager", "LastLoadedDPI", "96") ?? "96");
        var scale = 96 / (float?)currentDPI ?? 96;
        return scale;
    }

    public static async Task GrantAccess(StoreAccessTargetIds target, bool conptySignal)
    {
        try
        {
            if (!TryResolveStoreTarget(target, out string dataRoot, out StoreDirectoryIds directory))
                throw new UnauthorizedAccessException($"The Store access target {target} is not allowed for this installation.");

            // Only the user the tray runs for gets write access: these directories hold
            // the executables that the tray starts elevated.
            SecurityIdentifier user = WindowsIdentity.GetCurrent().User
                ?? throw new InvalidOperationException("Cannot get the current user.");
            StoreAccessGrant.Grant(dataRoot, directory, user, ReadRegisteredMsiDirectory());
            if (conptySignal)
                await PipeHelper.SendGrantAccessPacket(true);
            return;
        }
        catch (Exception ex)
        {
            Logger.Instance.CreateErrorLog(nameof(Utils), $"Cannot grant access for Store target {target}. Exception message: {ex.Message}");
        }

        if (conptySignal)
            await PipeHelper.SendGrantAccessPacket(false);
    }

    private static bool TryResolveStoreTarget(
        StoreAccessTargetIds target,
        out string dataRoot,
        out StoreDirectoryIds directory)
    {
        bool applicationDirectory;
        switch (target)
        {
            case StoreAccessTargetIds.ApplicationStore:
                applicationDirectory = true;
                directory = StoreDirectoryIds.Store;
                break;
            case StoreAccessTargetIds.ApplicationItems:
                applicationDirectory = true;
                directory = StoreDirectoryIds.Items;
                break;
            case StoreAccessTargetIds.ApplicationLocalCache:
                applicationDirectory = true;
                directory = StoreDirectoryIds.LocalCache;
                break;
            case StoreAccessTargetIds.ApplicationRepoCache:
                applicationDirectory = true;
                directory = StoreDirectoryIds.RepoCache;
                break;
            case StoreAccessTargetIds.ProfileStore:
                applicationDirectory = false;
                directory = StoreDirectoryIds.Store;
                break;
            case StoreAccessTargetIds.ProfileItems:
                applicationDirectory = false;
                directory = StoreDirectoryIds.Items;
                break;
            case StoreAccessTargetIds.ProfileLocalCache:
                applicationDirectory = false;
                directory = StoreDirectoryIds.LocalCache;
                break;
            case StoreAccessTargetIds.ProfileRepoCache:
                applicationDirectory = false;
                directory = StoreDirectoryIds.RepoCache;
                break;
            default:
                dataRoot = string.Empty;
                directory = default;
                return false;
        }

        if (applicationDirectory)
        {
            dataRoot = Utils.GetDataDirectory();
            return !string.IsNullOrWhiteSpace(dataRoot);
        }

        dataRoot = TrustedPaths.GetDesktopUserDataDirectory() ?? string.Empty;
        return dataRoot.Length > 0;
    }
}
