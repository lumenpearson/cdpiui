#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

#if UPDATE_TOOL
namespace Update;
#elif ELEVATED_LAUNCHER
namespace CDPIUI.ElevatedLauncher;
#else
namespace CDPIUI.Shared.Security;
#endif

/// <summary>
/// Checks that the signed-in desktop user cannot replace privileged application programs or
/// redirect any directory in their path. The check uses the desktop shell token because an
/// elevated process can run under another administrator account after over-the-shoulder UAC.
/// </summary>
public static class PrivilegedPathTrust
{
    private const int MaxProtectedTreeEntries = 100000;

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenDuplicate = 0x0002;
    private const uint TokenQuery = 0x0008;
    private const int TokenElevation = 20;

    private const uint OwnerSecurityInformation = 0x00000001;
    private const uint GroupSecurityInformation = 0x00000002;
    private const uint DaclSecurityInformation = 0x00000004;
    private const uint MaximumAllowed = 0x02000000;

    internal const uint FileWriteData = 0x00000002;
    internal const uint FileAppendData = 0x00000004;
    internal const uint FileWriteExtendedAttributes = 0x00000010;
    internal const uint FileDeleteChild = 0x00000040;
    internal const uint FileWriteAttributes = 0x00000100;
    internal const uint Delete = 0x00010000;
    internal const uint WriteDac = 0x00040000;
    internal const uint WriteOwner = 0x00080000;

    private const uint FileGenericRead = 0x00120089;
    private const uint FileGenericWrite = 0x00120116;
    private const uint FileGenericExecute = 0x001200A0;
    private const uint FileAllAccess = 0x001F01FF;

    private const uint ErrorInsufficientBuffer = 122;
    private const int FileObject = 1;
    private const int SecurityImpersonation = 2;

    /// <summary>
    /// Returns true when the application directory, every ancestor and each named adjacent file
    /// cannot be changed or redirected by the signed-in desktop user.
    /// </summary>
    public static bool IsProtectedApplicationDirectory(
        string? applicationDirectory,
        params string?[] privilegedFiles) =>
        CheckApplicationDirectory(applicationDirectory, TimeSpan.Zero, privilegedFiles);

    // Task Scheduler can start the launcher before the interactive shell publishes its window.
    internal static bool IsProtectedApplicationDirectoryAtLogon(
        string? applicationDirectory,
        params string?[] privilegedFiles) =>
        CheckApplicationDirectory(applicationDirectory, TimeSpan.FromSeconds(15), privilegedFiles);

    private static bool CheckApplicationDirectory(
        string? applicationDirectory,
        TimeSpan shellWait,
        string?[] privilegedFiles)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ||
            !TryNormalizeLocalPath(applicationDirectory, out string fullDirectory))
        {
            return false;
        }
        fullDirectory = TrimEndingDirectorySeparators(fullDirectory);

        IntPtr desktopToken = OpenDesktopUserToken(shellWait);
        if (desktopToken == IntPtr.Zero)
            return false;

        try
        {
            if (!IsProtectedDirectoryChain(fullDirectory, desktopToken))
                return false;

            foreach (string? privilegedFile in privilegedFiles)
            {
                if (!TryNormalizeLocalPath(privilegedFile, out string fullFile) ||
                    !string.Equals(Path.GetDirectoryName(fullFile), fullDirectory, StringComparison.OrdinalIgnoreCase) ||
                    !TryGetAttributes(fullFile, expectDirectory: false, out _) ||
                    !TryGetGrantedAccess(fullFile, desktopToken, out uint grantedAccess) ||
                    HasDangerousAccess(grantedAccess, protectsContents: true))
                {
                    return false;
                }
            }

            return true;
        }
        finally
        {
            CloseHandle(desktopToken);
        }
    }

    /// <summary>
    /// Returns true when the desktop user cannot change any existing file or directory in a
    /// bounded tree. Call this after privileged staging is complete and before consuming it.
    /// </summary>
    public static bool IsProtectedDirectoryTree(string? root)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ||
            !TryNormalizeLocalPath(root, out string fullRoot))
        {
            return false;
        }
        fullRoot = TrimEndingDirectorySeparators(fullRoot);

        IntPtr desktopToken = OpenDesktopUserToken(TimeSpan.Zero);
        if (desktopToken == IntPtr.Zero)
            return false;

        try
        {
            if (!IsProtectedDirectoryChain(fullRoot, desktopToken))
                return false;

            var pending = new Stack<string>();
            pending.Push(fullRoot);
            int entryCount = 0;
            while (pending.TryPop(out string? directory))
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (++entryCount > MaxProtectedTreeEntries)
                        return false;
                    if (!TryGetAttributes(entry, expectDirectory: null, out FileAttributes attributes) ||
                        !TryGetGrantedAccess(entry, desktopToken, out uint grantedAccess) ||
                        HasDangerousAccess(grantedAccess, protectsContents: true))
                    {
                        return false;
                    }
                    if ((attributes & FileAttributes.Directory) != 0)
                        pending.Push(entry);
                }
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            CloseHandle(desktopToken);
        }
    }

    internal static bool HasDangerousAccess(uint grantedAccess, bool protectsContents)
    {
        uint dangerous = FileWriteExtendedAttributes | FileDeleteChild | FileWriteAttributes |
            Delete | WriteDac | WriteOwner;
        if (protectsContents)
            dangerous |= FileWriteData | FileAppendData;
        return (grantedAccess & dangerous) != 0;
    }

    private static bool IsProtectedDirectoryChain(string fullDirectory, IntPtr desktopToken)
    {
        List<string> directoryChain = GetDirectoryChain(fullDirectory);
        if (directoryChain.Count == 0)
            return false;

        foreach (string directory in directoryChain)
        {
            if (!TryGetAttributes(directory, expectDirectory: true, out _) ||
                !TryGetGrantedAccess(directory, desktopToken, out uint grantedAccess))
            {
                return false;
            }

            bool protectsContents = string.Equals(directory, fullDirectory, StringComparison.OrdinalIgnoreCase);
            if (HasDangerousAccess(grantedAccess, protectsContents))
                return false;
        }
        return true;
    }

    internal static bool TryNormalizeLocalPath(string? path, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            if (!Path.IsPathFullyQualified(path))
                return false;

            string normalized = Path.GetFullPath(path);
            // Remote and device paths do not have a local desktop-token boundary.
            if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
                return false;

            fullPath = normalized;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string TrimEndingDirectorySeparators(string path)
    {
        int rootLength = Path.GetPathRoot(path)?.Length ?? 0;
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length < rootLength ? path.Substring(0, rootLength) : trimmed;
    }

    private static List<string> GetDirectoryChain(string directory)
    {
        var chain = new List<string>();
        try
        {
            for (DirectoryInfo? current = new(directory); current != null; current = current.Parent)
                chain.Add(TrimEndingDirectorySeparators(current.FullName));
            chain.Reverse();
            return chain;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return [];
        }
    }

    private static bool TryGetAttributes(string path, bool? expectDirectory, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(path);
            bool isDirectory = (attributes & FileAttributes.Directory) != 0;
            return (expectDirectory == null || isDirectory == expectDirectory.Value) &&
                (attributes & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            attributes = default;
            return false;
        }
    }

    private static bool TryGetGrantedAccess(string path, IntPtr token, out uint grantedAccess)
    {
        grantedAccess = 0;
        uint result = GetNamedSecurityInfo(
            path,
            FileObject,
            OwnerSecurityInformation | GroupSecurityInformation | DaclSecurityInformation,
            out _,
            out _,
            out _,
            out _,
            out IntPtr securityDescriptor);
        if (result != 0 || securityDescriptor == IntPtr.Zero)
            return false;

        try
        {
            var mapping = new GenericMapping
            {
                GenericRead = FileGenericRead,
                GenericWrite = FileGenericWrite,
                GenericExecute = FileGenericExecute,
                GenericAll = FileAllAccess,
            };

            uint privilegeSetLength = 0;
            _ = AccessCheck(
                securityDescriptor,
                token,
                MaximumAllowed,
                ref mapping,
                IntPtr.Zero,
                ref privilegeSetLength,
                out _,
                out _);
            if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer || privilegeSetLength == 0)
                return false;

            IntPtr privilegeSet = Marshal.AllocHGlobal(checked((int)privilegeSetLength));
            try
            {
                if (!AccessCheck(
                    securityDescriptor,
                    token,
                    MaximumAllowed,
                    ref mapping,
                    privilegeSet,
                    ref privilegeSetLength,
                    out grantedAccess,
                    out _))
                {
                    grantedAccess = 0;
                    return false;
                }
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(privilegeSet);
            }
        }
        finally
        {
            LocalFree(securityDescriptor);
        }
    }

    private static IntPtr OpenDesktopUserToken(TimeSpan shellWait)
    {
        Stopwatch? elapsed = shellWait > TimeSpan.Zero ? Stopwatch.StartNew() : null;
        while (true)
        {
            IntPtr token = OpenShellToken();
            if (token != IntPtr.Zero)
                return token;
            if (elapsed == null || elapsed.Elapsed >= shellWait)
                break;
            Thread.Sleep(250);
        }

        // Without the shell, only a non-elevated caller can use its own desktop identity.
        // An elevated caller may run under a different account from the desktop user.
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery | TokenDuplicate, out IntPtr processToken))
            return IntPtr.Zero;
        try
        {
            if (!GetTokenInformation(processToken, TokenElevation, out int elevated, sizeof(int), out _) ||
                elevated != 0)
            {
                return IntPtr.Zero;
            }
            return DuplicateToken(processToken, SecurityImpersonation, out IntPtr duplicate)
                ? duplicate
                : IntPtr.Zero;
        }
        finally
        {
            CloseHandle(processToken);
        }
    }

    private static IntPtr OpenShellToken()
    {
        IntPtr shellWindow = GetShellWindow();
        if (shellWindow != IntPtr.Zero &&
            GetWindowThreadProcessId(shellWindow, out uint shellProcessId) != 0)
        {
            IntPtr shellProcess = OpenProcess(ProcessQueryLimitedInformation, false, shellProcessId);
            if (shellProcess != IntPtr.Zero)
            {
                try
                {
                    IntPtr shellToken = DuplicateProcessToken(shellProcess);
                    if (shellToken != IntPtr.Zero)
                        return shellToken;
                }
                finally
                {
                    CloseHandle(shellProcess);
                }
            }
        }

        return IntPtr.Zero;
    }

    private static IntPtr DuplicateProcessToken(IntPtr process)
    {
        if (!OpenProcessToken(process, TokenQuery | TokenDuplicate, out IntPtr processToken))
            return IntPtr.Zero;
        try
        {
            return DuplicateToken(processToken, SecurityImpersonation, out IntPtr duplicate)
                ? duplicate
                : IntPtr.Zero;
        }
        finally
        {
            CloseHandle(processToken);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GenericMapping
    {
        public uint GenericRead;
        public uint GenericWrite;
        public uint GenericExecute;
        public uint GenericAll;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetNamedSecurityInfo(
        string objectName,
        int objectType,
        uint securityInformation,
        out IntPtr owner,
        out IntPtr group,
        out IntPtr dacl,
        out IntPtr sacl,
        out IntPtr securityDescriptor);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AccessCheck(
        IntPtr securityDescriptor,
        IntPtr clientToken,
        uint desiredAccess,
        ref GenericMapping genericMapping,
        IntPtr privilegeSet,
        ref uint privilegeSetLength,
        out uint grantedAccess,
        [MarshalAs(UnmanagedType.Bool)] out bool accessStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint desiredAccess, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr token,
        int informationClass,
        out int information,
        int informationLength,
        out int returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateToken(IntPtr existingToken, int impersonationLevel, out IntPtr duplicateToken);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
