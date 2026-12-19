using CDPIUI.Shared.Basic.CommandLine;
using CDPIUI.Shared.Basic.Filesystem;
using CDPIUI.Shared.Secrets;
using CDPIUI.Shared.Security;
using CDPIUI.TrayIcon.Helper.Basic;

namespace CDPIUI.TrayIcon.Helper;

/// <summary>
/// Decides whether the elevated tray may start a program from the data directory of the user,
/// with the given arguments. The user, and every program of the user, can change files there,
/// so a changed component, Lua script or argument file would otherwise get administrator
/// rights without a UAC prompt.
/// </summary>
public static class ExecutableTrust
{
    private static readonly SemaphoreSlim StoreLock = new(1, 1);

    // The question blocks the start (and the caller's locks) until it is answered.
    private static readonly TimeSpan QuestionTimeout = TimeSpan.FromMinutes(2);

    // A Lua file the arguments give the component is read whole to hash it.
    private const long MaxCodeFileBytes = 16 << 20;

    private static readonly HashSet<string> ApplicationExecutableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CDPIUI.exe",
        "CDPIUI_TrayIcon.exe",
        "CDPIUI_ElevatedLauncher.exe",
        "EditHostFile.exe",
        ApplicationUpdateLaunchPolicy.UpdaterFileName,
        ApplicationUpdateLaunchPolicy.PendingUpdaterFileName,
    };

    // Under the installation directory, which only administrators can change in an MSI installation.
    private static string ApprovalFile => Path.Combine(Utils.GetDataDirectory(), ".trust", "approved.txt");

    /// <summary>
    /// Locks the program, the code files of its folder and the files its arguments refer to,
    /// then checks them. Returns null when the program must not start. Dispose the result after
    /// the process has exited.
    /// </summary>
    /// <param name="executable">The program</param>
    /// <param name="arguments">Its command line; options that write a file must stay in the
    /// application directories, and Lua code it passes must be approved like the program</param>
    /// <param name="baseDirectory">The folder for relative paths in the arguments (the working directory)</param>
    /// <param name="operation">For the log</param>
    public static async Task<ExecutableLease?> AcquireAsync(string executable, string? arguments, string? baseDirectory, string operation)
    {
        if (!TrustedPaths.IsAllowed(executable, operation))
            return null;

        string fullPath = Path.GetFullPath(executable);
        string applicationDirectory = Utils.GetDataDirectory();
        if (!IsComponentNameAllowed(fullPath, applicationDirectory))
        {
            Logger.Instance.CreateWarningLog(nameof(ExecutableTrust),
                $"Rejected {operation} for \"{fullPath}\": application executables cannot be used as components");
            return null;
        }

        bool protectedInstallationProgram = TrustedPathValidator.IsInside(fullPath, [applicationDirectory]) &&
            PrivilegedPathTrust.IsProtectedDirectoryTree(Path.GetDirectoryName(fullPath));
        ExecutableLease lease;
        try
        {
            // An installation subdirectory can have its own access rules. Skip the code-file
            // lease only after checking the whole executable folder, including its dependencies.
            lease = protectedInstallationProgram ? ExecutableLease.CreateEmpty() : ExecutableLease.Open(fullPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Logger.Instance.CreateWarningLog(nameof(ExecutableTrust), $"Cannot lock the files of {fullPath}: {exception.Message}");
            return null;
        }

        try
        {
            if (!IsComponentIdentityAllowed(fullPath, applicationDirectory, lease))
                return Reject(lease, operation, fullPath, "cannot establish a distinct component identity");

            string? rejection = CheckArguments(lease, arguments, baseDirectory, out List<CodeReference> code);
            if (rejection != null)
            {
                Logger.Instance.CreateWarningLog(nameof(ExecutableTrust), $"Rejected {operation} for \"{fullPath}\": {rejection}");
                lease.Dispose();
                return null;
            }

            await StoreLock.WaitAsync();
            try
            {
                Dictionary<string, string> approved = LoadApprovals();
                bool changed = false;

                if (!protectedInstallationProgram)
                {
                    string fingerprint = lease.ComputeFingerprint();
                    if (!(approved.TryGetValue(fullPath, out string? known) && known == fingerprint))
                    {
                        bool trusted = await IsSignedStoreItemAsync(fullPath) || AskUser(ProgramQuestion(fullPath, lease));
                        if (!trusted)
                            return Reject(lease, operation, fullPath, "the files are new or changed and were not approved");
                        approved[fullPath] = fingerprint;
                        changed = true;
                    }
                }

                foreach (CodeReference reference in code)
                {
                    string key = ExecutableApprovals.CodeKey(reference.Hash);
                    if (approved.ContainsKey(key))
                        continue;
                    if (!AskUser(CodeQuestion(fullPath, reference)))
                        return Reject(lease, operation, fullPath, "the Lua code of the arguments is new or changed and was not approved");
                    approved[key] = reference.Hash;
                    changed = true;
                }

                if (changed)
                    SaveApprovals(approved);
                return lease;
            }
            finally
            {
                StoreLock.Release();
            }
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Application executables have capability-specific launch paths. They must not be
    /// repurposed through the generic elevated component-start command and its client-selected
    /// arguments. Store components in subdirectories remain eligible for the existing checks.
    /// </summary>
    internal static bool IsComponentNameAllowed(string executable, string applicationDirectory)
    {
        try
        {
            string fullExecutable = Path.GetFullPath(executable);
            string fileName = Path.GetFileName(fullExecutable).TrimEnd(' ', '.');
            if (ApplicationExecutableNames.Contains(fileName))
                return false;

            string? executableDirectory = Path.GetDirectoryName(fullExecutable);
            string normalizedApplicationDirectory = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(applicationDirectory));
            return executableDirectory != null && !string.Equals(
                Path.TrimEndingDirectorySeparator(executableDirectory),
                normalizedApplicationDirectory,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    // Check file identity after taking the lease and before asking for approval. A protected
    // installation folder uses an empty lease and its executable can be read directly.
    internal static bool IsComponentIdentityAllowed(
        string executable, string applicationDirectory, ExecutableLease lease)
    {
        try
        {
            if (lease.Root.Length != 0 && !lease.Holds(executable))
                return false;
            return !ApplicationUpdateLaunchPolicy.IsApplicationUpdater(
                executable, applicationDirectory, lease.ReadFileIdentity);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // config.ini of GoodCheck names the folder and the program of each component it starts.
    private static readonly (string Section, string FolderKey, string ExecutableKey)[] GoodCheckComponents =
    {
        ("Zapret", "ZapretFolder", "ZapretExecutableName"),
        ("GoodbyeDPI", "GoodbyeDPIFolder", "GoodbyeDPIExecutableName"),
        ("ByeDPI", "ByeDPIFolder", "ByeDPIExecutableName"),
    };

    /// <summary>
    /// GoodCheck runs with administrator rights and starts the components itself: the program
    /// from the folders of its config.ini, with each line of the strategy list (-s) as the
    /// arguments. Both files are in folders the user can change, so the tray locks them, checks
    /// the component folders like a program it starts, and checks every strategy like the
    /// arguments of a component. Returns the leases to keep until GoodCheck exits, or null.
    /// </summary>
    public static Task<List<ExecutableLease>?> AcquireGoodCheckChildrenAsync(
        ExecutableLease goodCheckLease, string goodCheckExecutable, string arguments) =>
        AcquireGoodCheckChildrenAsync(goodCheckLease, goodCheckExecutable, arguments,
            Utils.GetDataDirectory(), OpenFolder, ApproveFolderAsync);

    internal static async Task<List<ExecutableLease>?> AcquireGoodCheckChildrenAsync(
        ExecutableLease goodCheckLease, string goodCheckExecutable, string arguments,
        string applicationDirectory, Func<string, string, ExecutableLease?> openFolder,
        Func<ExecutableLease, Task<bool>> approveFolder)
    {
        const string operation = "GoodCheck component start";
        string goodCheckDirectory = Path.GetDirectoryName(Path.GetFullPath(goodCheckExecutable))!;
        var leases = new List<ExecutableLease>();
        try
        {
            string? config = ReadLocked(goodCheckLease, Path.Combine(goodCheckDirectory, "config.ini"));
            if (config == null)
                return RejectAll(leases, "cannot lock config.ini of GoodCheck");

            // Every value of these keys is checked, in any section: whichever one GoodCheck reads
            // (the first, the last, another section) has been checked.
            List<(string Key, string Value)> entries = ParseIniEntries(config);
            foreach (var (section, folderKey, executableKey) in GoodCheckComponents)
            {
                string[] executableNames = entries
                    .Where(entry => entry.Key.Equals(executableKey, StringComparison.OrdinalIgnoreCase))
                    .Select(entry => Unquote(entry.Value))
                    .Where(name => name.Length > 0)
                    .ToArray();
                foreach (string executableName in executableNames)
                {
                    if (executableName.IndexOfAny(['\\', '/', ':']) >= 0)
                        return RejectAll(leases, $"the program name of {section} in config.ini is a path: {executableName}");
                }
                foreach (var (_, value) in entries.Where(entry => entry.Key.Equals(folderKey, StringComparison.OrdinalIgnoreCase)))
                {
                    string folder = Unquote(value);
                    if (folder.Length == 0)
                        continue;
                    if (!Path.IsPathFullyQualified(folder))
                        return RejectAll(leases, $"the folder of {section} in config.ini is not a full path: {folder}");
                    if (!Directory.Exists(folder))
                        continue;

                    var childPaths = new List<string>();
                    foreach (string executableName in executableNames)
                    {
                        string programName = executableName.TrimEnd(' ', '.');
                        // Windows can append .exe when a process start names a program without an extension.
                        if (!Path.HasExtension(programName))
                            programName += ".exe";
                        string childPath = Path.Combine(folder, programName);
                        if (!IsComponentNameAllowed(childPath, applicationDirectory))
                            return RejectAll(leases, $"the program of {section} uses an application maintenance role: {childPath}");
                        childPaths.Add(childPath);
                    }

                    ExecutableLease? componentLease = openFolder(folder, operation);
                    if (componentLease == null)
                        return RejectAll(leases, $"the folder of {section} in config.ini was rejected: {folder}");
                    leases.Add(componentLease);
                    foreach (string childPath in childPaths)
                    {
                        if (!IsComponentIdentityAllowed(childPath, applicationDirectory, componentLease))
                            return RejectAll(leases, $"cannot establish a distinct component identity for {section}");
                    }
                    if (!await approveFolder(componentLease))
                        return RejectAll(leases, $"the folder of {section} was not approved: {folder}");
                }
            }

            string? strategyFile = GetOptionValue(arguments, "-s");
            if (strategyFile != null)
            {
                string fullStrategyFile = Path.GetFullPath(Path.Combine(goodCheckDirectory, strategyFile));
                if (!TrustedPaths.IsAllowed(fullStrategyFile, operation))
                    return RejectAll(leases, $"the strategy list is outside the application directories: {fullStrategyFile}");
                string? strategies = ReadLocked(goodCheckLease, fullStrategyFile);
                if (strategies == null)
                    return RejectAll(leases, $"cannot lock the strategy list {fullStrategyFile}");

                var code = new List<CodeReference>();
                foreach (string line in strategies.Split('\n').Select(text => text.Trim()))
                {
                    if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal) || line.StartsWith(";", StringComparison.Ordinal))
                        continue;
                    // No folder for relative paths: a strategy may not write or load a file by a relative path.
                    string? rejection = CheckArguments(goodCheckLease, line, baseDirectory: null, out List<CodeReference> lineCode);
                    if (rejection != null)
                        return RejectAll(leases, $"a strategy is not allowed: {rejection}");
                    code.AddRange(lineCode);
                }
                if (!await ApproveCodeAsync(goodCheckExecutable, code))
                    return RejectAll(leases, "the Lua code of a strategy was not approved");
            }
            return leases;
        }
        catch
        {
            foreach (ExecutableLease lease in leases)
                lease.Dispose();
            throw;
        }
    }

    private static List<ExecutableLease>? RejectAll(List<ExecutableLease> leases, string reason)
    {
        Logger.Instance.CreateWarningLog(nameof(ExecutableTrust), $"Rejected GoodCheck start: {reason}");
        foreach (ExecutableLease lease in leases)
            lease.Dispose();
        return null;
    }

    private static ExecutableLease? OpenFolder(string folder, string operation)
    {
        string fullFolder = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
        if (!TrustedPaths.IsAllowed(fullFolder + Path.DirectorySeparatorChar, operation))
            return null;
        if (TrustedPathValidator.IsInside(fullFolder + Path.DirectorySeparatorChar, [Utils.GetDataDirectory()]) &&
            PrivilegedPathTrust.IsProtectedDirectoryTree(fullFolder))
        {
            return ExecutableLease.CreateEmpty();
        }

        try
        {
            return ExecutableLease.OpenFolder(fullFolder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Logger.Instance.CreateWarningLog(nameof(ExecutableTrust), $"Cannot lock the files of {fullFolder}: {exception.Message}");
            return null;
        }
    }

    private static async Task<bool> ApproveFolderAsync(ExecutableLease lease)
    {
        // OpenFolder returns an empty lease only for a protected installation folder.
        string fullFolder = lease.Root;
        if (fullFolder.Length == 0)
            return true;

        string fingerprint = lease.ComputeFingerprint();
        await StoreLock.WaitAsync();
        try
        {
            Dictionary<string, string> approved = LoadApprovals();
            if (approved.TryGetValue(fullFolder, out string? known) && known == fingerprint)
                return true;
            string? program = lease.Paths.FirstOrDefault(path => path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
            bool trusted = (program != null && await IsSignedStoreItemAsync(program)) ||
                AskUser(ProgramQuestion(program ?? fullFolder, lease));
            if (!trusted)
                return false;
            approved[fullFolder] = fingerprint;
            SaveApprovals(approved);
            return true;
        }
        finally
        {
            StoreLock.Release();
        }
    }

    private static async Task<bool> ApproveCodeAsync(string fullPath, List<CodeReference> code)
    {
        if (code.Count == 0)
            return true;
        await StoreLock.WaitAsync();
        try
        {
            Dictionary<string, string> approved = LoadApprovals();
            bool changed = false;
            foreach (CodeReference reference in code.GroupBy(item => item.Hash).Select(group => group.First()))
            {
                string key = ExecutableApprovals.CodeKey(reference.Hash);
                if (approved.ContainsKey(key))
                    continue;
                if (!AskUser(CodeQuestion(fullPath, reference)))
                    return false;
                approved[key] = reference.Hash;
                changed = true;
            }
            if (changed)
                SaveApprovals(approved);
            return true;
        }
        finally
        {
            StoreLock.Release();
        }
    }

    private static string? ReadLocked(ExecutableLease lease, string path)
    {
        try
        {
            return File.Exists(path) ? lease.ReadArgumentFile(path) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Logger.Instance.CreateWarningLog(nameof(ExecutableTrust), $"Cannot lock {path}: {exception.Message}");
            return null;
        }
    }

    // The value after an option of GoodCheck such as -s "path".
    private static string? GetOptionValue(string arguments, string option)
    {
        IReadOnlyList<string> tokens = CommandLineTokens.Tokenize(arguments);
        for (int index = 0; index + 1 < tokens.Count; index++)
        {
            if (string.Equals(tokens[index], option, StringComparison.OrdinalIgnoreCase))
                return CommandLineTokens.Unquote(tokens[index + 1]);
        }
        return null;
    }

    // Every key=value line of an INI file, comments and section headers left out.
    private static List<(string Key, string Value)> ParseIniEntries(string text)
    {
        var entries = new List<(string, string)>();
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim().TrimStart('﻿');
            if (line.Length == 0 || line[0] == ';' || line[0] == '#' || line[0] == '[')
                continue;
            int equals = line.IndexOf('=');
            if (equals > 0)
                entries.Add((line.Substring(0, equals).Trim(), line.Substring(equals + 1).Trim()));
        }
        return entries;
    }

    private static string Unquote(string value) => value.Trim().Trim('"', '\'').Trim();

    private static ExecutableLease? Reject(ExecutableLease lease, string operation, string fullPath, string reason)
    {
        Logger.Instance.CreateWarningLog(nameof(ExecutableTrust), $"Rejected {operation} for \"{fullPath}\": {reason}");
        lease.Dispose();
        return null;
    }

    private sealed record CodeReference(string? File, string Text, string Hash);

    /// <summary>
    /// Checks the arguments with the files they refer to locked by the lease: options that write
    /// a file stay in the application directories and their folders cannot be swapped for a
    /// link, and the Lua code given by --lua-init (inline, or a file outside the locked
    /// component folder) is collected for approval. Returns the reason to reject, or null.
    /// </summary>
    private static string? CheckArguments(ExecutableLease lease, string? arguments, string? baseDirectory, out List<CodeReference> code)
    {
        code = new List<CodeReference>();
        var writeTargets = new List<string>();
        var luaValues = new List<(string Value, string? BaseDirectory)>();

        string? unsafeOption = FileWritingOptions.FindOutsideWrite(
            arguments, TrustedPaths.AllowedRoots, baseDirectory, followArgumentFiles: true,
            readArgumentFile: lease.ReadArgumentFile, writeTargets: writeTargets, luaInitValues: luaValues);
        if (unsafeOption != null)
            return $"the arguments write a file outside the application directories: {unsafeOption}";

        try
        {
            foreach (string target in writeTargets.Distinct(StringComparer.OrdinalIgnoreCase))
                lease.GuardWriteTarget(target, TrustedPaths.AllowedRoots);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"a file the arguments write is not safe: {exception.Message}";
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (value, valueBase) in luaValues)
        {
            CodeReference reference;
            if (value.StartsWith("@", StringComparison.Ordinal))
            {
                string? file = Resolve(value.Substring(1).Trim(), valueBase);
                if (file == null)
                    return $"cannot resolve the Lua file {value}";
                if (lease.Holds(file))
                    continue; // A file of the component folder: part of the program fingerprint.
                try
                {
                    byte[] content = lease.LockAndRead(file, MaxCodeFileBytes);
                    reference = new CodeReference(file, file, ExecutableLease.HashText("file\n" + file.ToLowerInvariant() + "\n" + ExecutableLease.HashBytes(content)));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    return $"cannot lock the Lua file {file}: {exception.Message}";
                }
            }
            else
            {
                reference = new CodeReference(null, value, ExecutableLease.HashText("inline\n" + value));
            }
            if (seen.Add(reference.Hash))
                code.Add(reference);
        }
        return null;
    }

    private static string? Resolve(string value, string? baseDirectory)
    {
        try
        {
            if (Path.IsPathRooted(value))
                return Path.GetFullPath(value);
            return baseDirectory == null ? null : Path.GetFullPath(Path.Combine(baseDirectory, value));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// A Store item whose signed catalog matches its code files needs no question. Lists and
    /// other data files are skipped, because the user can edit them.
    /// </summary>
    private static async Task<bool> IsSignedStoreItemAsync(string fullPath)
    {
        string? itemDirectory = ExecutableApprovals.GetStoreItemDirectory(fullPath);
        if (itemDirectory == null)
            return false;

        string catalog = Path.Combine(itemDirectory, "catalog.cat");
        if (!File.Exists(catalog))
            return false;

        var dataFiles = Directory.EnumerateFiles(itemDirectory, "*", SearchOption.AllDirectories)
            .Where(file => !ExecutableLease.CodeExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
            .Select(Path.GetFileName)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase);

        CatalogVerification result = await CatalogVerifier.VerifyAsync(catalog, itemDirectory, Secret.TrustedCertificates, dataFiles);
        if (result != CatalogVerification.Success)
            Logger.Instance.CreateInfoLog(nameof(ExecutableTrust), $"Store catalog check failed: {result}");
        return result == CatalogVerification.Success;
    }

    private static string ProgramQuestion(string fullPath, ExecutableLease lease) => string.Format(
        LocaleHelper.GetLocaleString("ExecutableTrustQuestion"),
        fullPath,
        lease.GetHash(fullPath),
        // Only a signature that WinVerifyTrust accepts names a signer: the certificate block of
        // a changed file still carries the old name.
        PackageStaging.GetVerifiedSigner(fullPath) ?? LocaleHelper.GetLocaleString("ExecutableTrustNoSignature"));

    private static string CodeQuestion(string fullPath, CodeReference reference)
    {
        const int MaxShown = 600;
        string shown = reference.File ?? LocaleHelper.GetLocaleString("ExecutableTrustInlineCode") + "\n" + reference.Text;
        if (shown.Length > MaxShown)
            shown = shown.Substring(0, MaxShown) + "…";
        return string.Format(LocaleHelper.GetLocaleString("ExecutableTrustCodeQuestion"), fullPath, shown, reference.Hash);
    }

    /// <summary>
    /// Shows the question in a window of the elevated tray. Programs of the user cannot press
    /// its buttons, because Windows blocks input from a lower integrity level. An unanswered
    /// question is closed after <see cref="QuestionTimeout"/> and counts as No, so a start does
    /// not hold the component and pipe locks forever.
    /// </summary>
    private static bool AskUser(string text) => AskForConsent(LocaleHelper.GetLocaleString("ExecutableTrustTitle"), text);

    internal static bool AskForConsent(string title, string text)
    {
        DialogResult answer = DialogResult.No;
        uint threadId = 0;
        var thread = new Thread(() =>
        {
            threadId = NativeMethods.GetCurrentThreadId();
            // Keep the owner and the question on this thread for timeout dismissal. The box is
            // not shown with DefaultDesktopOnly: Windows then creates it in a system process, so
            // the tray could not close it on the timeout and it stayed on screen after the start
            // had already been rejected.
            using var owner = new Form
            {
                TopMost = true,
                ShowInTaskbar = false,
                FormBorderStyle = FormBorderStyle.None,
                StartPosition = FormStartPosition.CenterScreen,
                Size = new Size(1, 1),
                Opacity = 0,
            };
            owner.Show();
            owner.Activate();
            answer = ShowConsentQuestion(owner, title, text, MessageBox.Show);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        if (thread.Join(QuestionTimeout))
            return answer == DialogResult.Yes;

        Logger.Instance.CreateWarningLog(nameof(ExecutableTrust), "The start question was not answered in time; the start is rejected.");
        NativeMethods.CloseThreadWindows(threadId);
        thread.Join(TimeSpan.FromSeconds(5));
        return false;
    }

    internal static DialogResult ShowConsentQuestion(
        IWin32Window owner, string title, string text,
        Func<IWin32Window, string, string, MessageBoxButtons, MessageBoxIcon,
            MessageBoxDefaultButton, MessageBoxOptions, DialogResult> show)
    {
        // A topmost owner alone can leave the question behind the GUI. WinForms passes
        // MB_TOPMOST through to MessageBoxW but does not name it in MessageBoxOptions.
        const MessageBoxOptions topmost = (MessageBoxOptions)0x00040000;
        return show(owner, text, title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2, topmost);
    }

    private static Dictionary<string, string> LoadApprovals()
    {
        try
        {
            string path = ApprovalFile;
            return PrivilegedPathTrust.IsProtectedApplicationDirectory(Path.GetDirectoryName(path), path)
                ? ExecutableApprovals.Load(path)
                : new(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Logger.Instance.CreateWarningLog(nameof(ExecutableTrust), $"Cannot read the approved programs: {exception.Message}");
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void SaveApprovals(Dictionary<string, string> approved)
    {
        try
        {
            string path = ApprovalFile;
            string directory = Path.GetDirectoryName(path)!;
            if (!Directory.Exists(directory) &&
                PrivilegedPathTrust.IsProtectedApplicationDirectory(Utils.GetDataDirectory()))
            {
                Directory.CreateDirectory(directory);
            }

            string?[] existingFiles = File.Exists(path) ? [path] : [];
            if (PrivilegedPathTrust.IsProtectedApplicationDirectory(directory, existingFiles))
                ExecutableApprovals.Save(path, approved);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Logger.Instance.CreateWarningLog(nameof(ExecutableTrust), $"Cannot save the approved programs: {exception.Message}");
        }
    }

    private static class NativeMethods
    {
        // A Yes/No message box ignores WM_CLOSE (it has no Cancel button), so No is pressed.
        private const uint WmCommand = 0x0111;
        private const int IdNo = 7;

        private delegate bool EnumThreadWindowsProc(IntPtr window, IntPtr parameter);

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool EnumThreadWindows(uint threadId, EnumThreadWindowsProc callback, IntPtr parameter);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        public static void CloseThreadWindows(uint threadId)
        {
            if (threadId == 0)
                return;
            EnumThreadWindows(threadId, (window, _) =>
            {
                PostMessage(window, WmCommand, (IntPtr)IdNo, IntPtr.Zero);
                return true;
            }, IntPtr.Zero);
        }
    }
}
