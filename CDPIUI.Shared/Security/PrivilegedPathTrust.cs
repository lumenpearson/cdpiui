#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

#if UPDATE_TOOL
namespace Update;
#elif ELEVATED_LAUNCHER
namespace CDPIUI.ElevatedLauncher;
#else
namespace CDPIUI.Shared.Security;
#endif

/// <summary>
/// Checks that only trusted Windows administration principals can change the privileged
/// application path. It applies the same policy with or without an interactive desktop.
/// </summary>
public static class PrivilegedPathTrust
{
    private const int MaxProtectedTreeEntries = 100000;

    private const uint OwnerSecurityInformation = 0x00000001;
    private const uint DaclSecurityInformation = 0x00000004;
    private const int FileObject = 1;
    private const int AclSizeInformationClass = 2;
    private const byte AccessAllowedAce = 0;
    private const byte AccessDeniedAce = 1;
    private const byte InheritOnlyAce = 0x08;
    private const int AceSizeOffset = 2;
    private const int AceMaskOffset = 4;
    private const int AceSidOffset = 8;
    private const int MinimumSidLength = 8;
    private const uint GenericAll = 0x10000000;
    private const uint GenericWrite = 0x40000000;

    internal const uint FileWriteData = 0x00000002;
    internal const uint FileAppendData = 0x00000004;
    internal const uint FileWriteExtendedAttributes = 0x00000010;
    internal const uint FileDeleteChild = 0x00000040;
    internal const uint FileWriteAttributes = 0x00000100;
    internal const uint Delete = 0x00010000;
    internal const uint WriteDac = 0x00040000;
    internal const uint WriteOwner = 0x00080000;

    /// <summary>
    /// Checks the application directory, its ancestors and the specified adjacent files.
    /// </summary>
    public static bool IsProtectedApplicationDirectory(
        string? applicationDirectory,
        params string?[] privilegedFiles)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ||
            !TryNormalizeLocalPath(applicationDirectory, out string fullDirectory))
        {
            return false;
        }
        fullDirectory = TrimEndingDirectorySeparators(fullDirectory);

        if (!IsProtectedDirectoryChain(fullDirectory))
            return false;

        foreach (string? privilegedFile in privilegedFiles)
        {
            if (!TryNormalizeLocalPath(privilegedFile, out string fullFile) ||
                !string.Equals(Path.GetDirectoryName(fullFile), fullDirectory, StringComparison.OrdinalIgnoreCase) ||
                !TryGetAttributes(fullFile, expectDirectory: false, out _) ||
                !HasProtectedAccess(fullFile, protectsContents: true))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Checks each existing file and directory in a bounded tree. Call this after privileged
    /// staging is complete and before consuming it.
    /// </summary>
    public static bool IsProtectedDirectoryTree(string? root)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ||
            !TryNormalizeLocalPath(root, out string fullRoot))
        {
            return false;
        }
        fullRoot = TrimEndingDirectorySeparators(fullRoot);

        try
        {
            if (!IsProtectedDirectoryChain(fullRoot))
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
                        !HasProtectedAccess(entry, protectsContents: true))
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
    }

    internal static bool HasDangerousAccess(uint grantedAccess, bool protectsContents)
    {
        uint dangerous = GenericAll | GenericWrite | FileWriteExtendedAttributes | FileDeleteChild | FileWriteAttributes |
            Delete | WriteDac | WriteOwner;
        if (protectsContents)
            dangerous |= FileWriteData | FileAppendData;
        return (grantedAccess & dangerous) != 0;
    }

    private static bool IsProtectedDirectoryChain(string fullDirectory)
    {
        List<string> directoryChain = GetDirectoryChain(fullDirectory);
        if (directoryChain.Count == 0)
            return false;

        foreach (string directory in directoryChain)
        {
            bool protectsContents = string.Equals(directory, fullDirectory, StringComparison.OrdinalIgnoreCase);
            if (!TryGetAttributes(directory, expectDirectory: true, out _) ||
                !HasProtectedAccess(directory, protectsContents))
            {
                return false;
            }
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

    private static bool HasProtectedAccess(string path, bool protectsContents)
    {
        uint result = GetNamedSecurityInfo(
            path,
            FileObject,
            OwnerSecurityInformation | DaclSecurityInformation,
            out IntPtr owner,
            out _,
            out IntPtr dacl,
            out _,
            out IntPtr securityDescriptor);
        if (result != 0 || securityDescriptor == IntPtr.Zero)
            return false;

        try
        {
            if (!IsTrustedPrincipal(owner) || dacl == IntPtr.Zero ||
                !GetAclInformation(dacl, out AclSizeInformation acl, Marshal.SizeOf<AclSizeInformation>(), AclSizeInformationClass))
            {
                return false;
            }

            for (uint index = 0; index < acl.AceCount; index++)
            {
                if (!GetAce(dacl, index, out IntPtr ace) || ace == IntPtr.Zero)
                    return false;
                byte type = Marshal.ReadByte(ace);
                byte flags = Marshal.ReadByte(ace, 1);
                if ((flags & InheritOnlyAce) != 0 || type == AccessDeniedAce)
                    continue;

                // Only an ordinary access-allowed ACE has a SID at this offset.
                int size = (ushort)Marshal.ReadInt16(ace, AceSizeOffset);
                if (type != AccessAllowedAce || size < AceSidOffset + MinimumSidLength)
                    return false;

                uint access = unchecked((uint)Marshal.ReadInt32(ace, AceMaskOffset));
                IntPtr sid = IntPtr.Add(ace, AceSidOffset);
                if (HasDangerousAccess(access, protectsContents) && !IsTrustedPrincipal(sid))
                    return false;
            }
            return true;
        }
        finally
        {
            LocalFree(securityDescriptor);
        }
    }

    private static bool IsTrustedPrincipal(IntPtr sid)
    {
        if (sid == IntPtr.Zero || !ConvertSidToStringSid(sid, out IntPtr value))
            return false;
        try
        {
            return IsTrustedPrincipal(Marshal.PtrToStringUni(value));
        }
        finally
        {
            LocalFree(value);
        }
    }

    internal static bool IsTrustedPrincipal(string? sid) => sid is
        "S-1-5-18" or // Local System
        "S-1-5-32-544" or // Built-in Administrators
        "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"; // TrustedInstaller

    [StructLayout(LayoutKind.Sequential)]
    private struct AclSizeInformation
    {
        public uint AceCount;
        public uint BytesInUse;
        public uint BytesFree;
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
    private static extern bool GetAclInformation(
        IntPtr acl,
        out AclSizeInformation information,
        int informationLength,
        int informationClass);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAce(IntPtr acl, uint index, out IntPtr ace);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSidToStringSid(IntPtr sid, out IntPtr stringSid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
