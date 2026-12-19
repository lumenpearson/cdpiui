using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using CDPIUI.Shared.Pipe.Models;
using Microsoft.Win32.SafeHandles;

namespace CDPIUI.TrayIcon.Helper;

/// <summary>
/// Opens a fixed Store directory through retained, no-follow handles and changes the ACL on the
/// exact final handle. Every held directory denies write and delete sharing until the change ends.
/// </summary>
internal static class StoreAccessGrant
{
    private const uint FileListDirectory = 0x0001;
    private const uint FileReadAttributes = 0x0080;
    private const uint ReadControl = 0x00020000;
    private const uint WriteDac = 0x00040000;
    private const uint FileShareNone = 0;
    private const uint FileShareRead = 0x00000001;
    private const uint Win32OpenExisting = 3;
    private const uint OpenExisting = 1;
    private const uint OpenIf = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint SynchronousIoNonAlert = 0x00000020;
    private const uint OpenDirectory = 0x00000001;
    private const uint Synchronize = 0x00100000;
    private const uint CaseInsensitive = 0x00000040;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint VolumeNameNt = 0x00000002;
    private const uint OwnerSecurityInformation = 0x00000001;
    private const uint DaclSecurityInformation = 0x00000004;
    private const byte SecurityDescriptorRevision = 1;
    private const ushort DaclPresent = 0x0004;
    private const ushort DaclAutoInherited = 0x0400;
    private const ushort DaclProtected = 0x1000;
    private const int FileAttributeTagInfo = 9;
    private const uint FileObject = 1;
    private const uint GrantAccessMode = 1;
    private const uint TrusteeIsSid = 0;
    private const uint TrusteeIsUser = 1;

    public static void Grant(string dataRoot, StoreDirectoryIds directory, SecurityIdentifier user,
        string? protectedMsiDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(dataRoot))
            throw new ArgumentException("The Store data root is required.", nameof(dataRoot));
        ArgumentNullException.ThrowIfNull(user);

        if (!Path.IsPathFullyQualified(dataRoot))
            throw new InvalidDataException("The Store data root must be an absolute path.");
        string fullDataRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot));
        string? pathRoot = Path.GetPathRoot(fullDataRoot);
        if (string.IsNullOrEmpty(pathRoot))
            throw new InvalidDataException($"The Store data root \"{dataRoot}\" is not an absolute path.");

        var handles = new List<SafeFileHandle>();
        try
        {
            SafeFileHandle current = OpenAbsoluteDirectory(pathRoot);
            handles.Add(current);
            RequireOrdinaryDirectory(current, pathRoot);

            foreach (string component in GetRelativeComponents(pathRoot, fullDataRoot))
            {
                current = OpenRelativeDirectory(current, component, create: false,
                    FileListDirectory | FileReadAttributes, FileShareRead);
                handles.Add(current);
                RequireOrdinaryDirectory(current, component);
            }

            if (protectedMsiDirectory != null)
            {
                if (!Path.IsPathFullyQualified(protectedMsiDirectory))
                    throw new InvalidDataException("The registered MSI directory must be an absolute path.");
                SafeFileHandle installed = OpenAbsoluteDirectory(Path.GetFullPath(protectedMsiDirectory), followReparsePoint: true);
                handles.Add(installed);
                RequireOrdinaryDirectory(installed, "the registered MSI directory");
                string dataPath = ReadFinalPath(current);
                string installedPath = ReadFinalPath(installed);
                if (string.Equals(dataPath, installedPath, StringComparison.OrdinalIgnoreCase) ||
                    dataPath.StartsWith(installedPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    installedPath.StartsWith(dataPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    throw new UnauthorizedAccessException("The Store data root overlaps the protected MSI directory.");
                }
            }

            string[] storeComponents = GetStoreComponents(directory);
            for (int index = 0; index < storeComponents.Length; index++)
            {
                bool final = index == storeComponents.Length - 1;
                uint access = FileListDirectory | FileReadAttributes | ReadControl;
                if (final)
                    access |= WriteDac;

                // Exclude another grant while this one reads and replaces the final DACL.
                current = OpenRelativeDirectory(current, storeComponents[index], create: true, access,
                    final ? FileShareNone : FileShareRead);
                handles.Add(current);
                RequireOrdinaryDirectory(current, storeComponents[index]);
                RequireSecurityDescriptor(current, storeComponents[index]);
            }

            AddModifyAccess(current, user);
        }
        finally
        {
            for (int index = handles.Count - 1; index >= 0; index--)
                handles[index].Dispose();
        }
    }

    private static string[] GetStoreComponents(StoreDirectoryIds directory) => directory switch
    {
        StoreDirectoryIds.Store => ["Store"],
        StoreDirectoryIds.Items => ["Store", "Items"],
        StoreDirectoryIds.LocalCache => ["Store", "Cache", "Local"],
        StoreDirectoryIds.RepoCache => ["Store", "Cache", "Repo"],
        _ => throw new ArgumentOutOfRangeException(nameof(directory)),
    };

    private static string[] GetRelativeComponents(string root, string path)
    {
        string relative = Path.GetRelativePath(root, path);
        if (relative == ".")
            return [];

        string[] components = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        if (Path.IsPathRooted(relative) ||
            Array.Exists(components, component =>
                component is "." or ".." || component.Contains(':') ||
                component.Contains(Path.DirectorySeparatorChar) || component.Contains(Path.AltDirectorySeparatorChar)))
        {
            throw new InvalidDataException($"The Store data root \"{path}\" has an invalid component.");
        }

        return components;
    }

    private static string ReadFinalPath(SafeFileHandle directory)
    {
        // The NT device name is independent of the drive letter used to open the directory.
        var path = new StringBuilder(260);
        uint length = GetFinalPathNameByHandleW(directory, path, (uint)path.Capacity, VolumeNameNt);
        if (length >= (uint)path.Capacity)
        {
            path.EnsureCapacity(checked((int)length));
            length = GetFinalPathNameByHandleW(directory, path, (uint)path.Capacity, VolumeNameNt);
        }
        if (length == 0)
            throw OpenError("the held directory", Marshal.GetLastWin32Error());
        if (length >= (uint)path.Capacity)
            throw new IOException("Cannot resolve the path of the held directory.");
        return path.ToString().TrimEnd(Path.DirectorySeparatorChar);
    }

    private static SafeFileHandle OpenAbsoluteDirectory(string path, bool followReparsePoint = false)
    {
        SafeFileHandle handle = CreateFileW(
            GetNativeDirectoryPath(path),
            FileListDirectory | FileReadAttributes,
            FileShareRead,
            IntPtr.Zero,
            Win32OpenExisting,
            FileFlagBackupSemantics | (followReparsePoint ? 0u : FileFlagOpenReparsePoint),
            IntPtr.Zero);
        if (!handle.IsInvalid)
            return handle;

        int error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw OpenError(path, error);
    }

    private static SafeFileHandle OpenRelativeDirectory(
        SafeFileHandle parent,
        string name,
        bool create,
        uint access,
        uint share)
    {
        IntPtr buffer = IntPtr.Zero;
        IntPtr namePointer = IntPtr.Zero;
        bool retained = false;
        try
        {
            parent.DangerousAddRef(ref retained);
            buffer = Marshal.StringToHGlobalUni(name);
            ushort length = checked((ushort)(name.Length * sizeof(char)));
            var unicodeName = new UnicodeString
            {
                Length = length,
                MaximumLength = checked((ushort)(length + sizeof(char))),
                Buffer = buffer,
            };
            namePointer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            Marshal.StructureToPtr(unicodeName, namePointer, false);
            var attributes = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = parent.DangerousGetHandle(),
                ObjectName = namePointer,
                Attributes = CaseInsensitive,
            };

            int status = NtCreateFile(
                out SafeFileHandle handle,
                access | Synchronize,
                ref attributes,
                out _,
                IntPtr.Zero,
                0,
                share,
                create ? OpenIf : OpenExisting,
                OpenReparsePoint | SynchronousIoNonAlert | OpenDirectory,
                IntPtr.Zero,
                0);
            if (status >= 0 && !handle.IsInvalid)
                return handle;

            handle?.Dispose();
            int error = status < 0 ? unchecked((int)RtlNtStatusToDosError(status)) : 6;
            throw OpenError(name, error);
        }
        finally
        {
            Marshal.FreeHGlobal(namePointer);
            Marshal.FreeHGlobal(buffer);
            if (retained)
                parent.DangerousRelease();
        }
    }

    private static void RequireOrdinaryDirectory(SafeFileHandle handle, string name)
    {
        if (!GetAttributeTagInfo(handle, FileAttributeTagInfo, out AttributeTagInfo info,
                (uint)Marshal.SizeOf<AttributeTagInfo>()))
        {
            throw OpenError(name, Marshal.GetLastWin32Error());
        }

        if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new UnauthorizedAccessException($"The Store path component \"{name}\" must be an ordinary directory.");
    }

    private static void RequireSecurityDescriptor(SafeFileHandle handle, string name)
    {
        uint result = GetSecurityInfo(
            handle,
            FileObject,
            OwnerSecurityInformation | DaclSecurityInformation,
            out IntPtr owner,
            out _,
            out IntPtr dacl,
            out _,
            out IntPtr descriptor);
        try
        {
            if (result != 0)
                throw OpenError(name, unchecked((int)result));
            if (owner == IntPtr.Zero || !IsValidSid(owner) || dacl == IntPtr.Zero || !IsValidAcl(dacl))
                throw new UnauthorizedAccessException($"The Store path component \"{name}\" has an unsafe security descriptor.");
        }
        finally
        {
            if (descriptor != IntPtr.Zero)
                LocalFree(descriptor);
        }
    }

    private static void AddModifyAccess(SafeFileHandle handle, SecurityIdentifier user)
    {
        uint result = GetSecurityInfo(
            handle,
            FileObject,
            OwnerSecurityInformation | DaclSecurityInformation,
            out IntPtr owner,
            out _,
            out IntPtr dacl,
            out _,
            out IntPtr descriptor);
        IntPtr newAcl = IntPtr.Zero;
        byte[] sid = new byte[user.BinaryLength];
        user.GetBinaryForm(sid, 0);
        GCHandle pinnedSid = GCHandle.Alloc(sid, GCHandleType.Pinned);
        try
        {
            if (result != 0)
                throw OpenError("the held Store directory", unchecked((int)result));
            if (owner == IntPtr.Zero || !IsValidSid(owner) || dacl == IntPtr.Zero || !IsValidAcl(dacl))
                throw new UnauthorizedAccessException("The held Store directory has an unsafe security descriptor.");

            var access = new ExplicitAccess
            {
                AccessPermissions = (uint)(FileSystemRights.Modify | FileSystemRights.Synchronize),
                AccessMode = GrantAccessMode,
                Inheritance = (uint)(InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit),
                Trustee = new Trustee
                {
                    TrusteeForm = TrusteeIsSid,
                    TrusteeType = TrusteeIsUser,
                    Name = pinnedSid.AddrOfPinnedObject(),
                },
            };
            result = SetEntriesInAclW(1, ref access, dacl, out newAcl);
            if (result != 0)
                throw OpenError("the held Store directory ACL", unchecked((int)result));

            if (newAcl == IntPtr.Zero || !IsValidAcl(newAcl))
                throw new UnauthorizedAccessException("The merged Store directory ACL is invalid.");
            if (!GetSecurityDescriptorControl(descriptor, out ushort control, out _))
                throw OpenError("the held Store directory descriptor", Marshal.GetLastWin32Error());

            var updatedDescriptor = new AbsoluteSecurityDescriptor
            {
                Revision = SecurityDescriptorRevision,
                Control = (ushort)(DaclPresent | (control & (DaclAutoInherited | DaclProtected))),
                Dacl = newAcl,
            };
            // Set the DACL of this object directly. Win32 SetSecurityInfo can update the
            // security descriptors of existing children while propagating inheritable rules.
            int status = NtSetSecurityObject(handle, DaclSecurityInformation, ref updatedDescriptor);
            if (status < 0)
                throw OpenError("the held Store directory ACL", unchecked((int)RtlNtStatusToDosError(status)));
        }
        finally
        {
            pinnedSid.Free();
            if (newAcl != IntPtr.Zero)
                LocalFree(newAcl);
            if (descriptor != IntPtr.Zero)
                LocalFree(descriptor);
        }
    }

    private static string GetNativeDirectoryPath(string path)
    {
        if (path.Length < 260 && !path.EndsWith(' ') && !path.EndsWith('.'))
            return path;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            path.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return path;
        }

        return path.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + path[2..]
            : @"\\?\" + path;
    }

    private static Exception OpenError(string name, int error)
    {
        string message = $"Cannot access \"{name}\" (Windows error {error}).";
        return error switch
        {
            2 => new FileNotFoundException(message, name),
            3 => new DirectoryNotFoundException(message),
            5 => new UnauthorizedAccessException(message),
            _ => new IOException(message, unchecked((int)(0x80070000u | ((uint)error & 0xffffu)))),
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public UIntPtr Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo
    {
        public FileAttributes Attributes;
        public uint ReparseTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Trustee
    {
        public IntPtr MultipleTrustee;
        public uint MultipleTrusteeOperation;
        public uint TrusteeForm;
        public uint TrusteeType;
        public IntPtr Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExplicitAccess
    {
        public uint AccessPermissions;
        public uint AccessMode;
        public uint Inheritance;
        public Trustee Trustee;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AbsoluteSecurityDescriptor
    {
        public byte Revision;
        public byte Reserved;
        public ushort Control;
        public IntPtr Owner;
        public IntPtr Group;
        public IntPtr Sacl;
        public IntPtr Dacl;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string path,
        uint access,
        uint share,
        IntPtr securityAttributes,
        uint disposition,
        uint flags,
        IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle handle, StringBuilder path, uint pathLength, uint flags);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtCreateFile(
        out SafeFileHandle handle,
        uint access,
        ref ObjectAttributes attributes,
        out IoStatusBlock status,
        IntPtr allocationSize,
        uint fileAttributes,
        uint share,
        uint disposition,
        uint options,
        IntPtr extendedAttributes,
        uint extendedAttributeLength);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint RtlNtStatusToDosError(int status);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAttributeTagInfo(
        SafeFileHandle handle,
        int informationClass,
        out AttributeTagInfo information,
        uint size);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityInfo(
        SafeFileHandle handle,
        uint objectType,
        uint securityInformation,
        out IntPtr owner,
        out IntPtr group,
        out IntPtr dacl,
        out IntPtr sacl,
        out IntPtr securityDescriptor);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorControl(
        IntPtr securityDescriptor, out ushort control, out uint revision);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtSetSecurityObject(
        SafeFileHandle handle, uint securityInformation, ref AbsoluteSecurityDescriptor descriptor);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint SetEntriesInAclW(
        uint count,
        ref ExplicitAccess entries,
        IntPtr oldAcl,
        out IntPtr newAcl);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsValidAcl(IntPtr acl);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsValidSid(IntPtr sid);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);
}
