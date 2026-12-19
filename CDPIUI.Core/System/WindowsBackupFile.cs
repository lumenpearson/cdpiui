using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CDPIUI.Core.System;

/// <summary>Holds the existing Windows backup and its directory chain through a text merge.</summary>
internal sealed class WindowsBackupFile : IDisposable
{
    private const uint FileListDirectory = 0x0001;
    private const uint FileReadAttributes = 0x0080;
    private const uint FileShareRead = 1;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;

    private readonly List<SafeFileHandle> _directories;
    private readonly string _path;
    private readonly int _writeOpenError;

    private WindowsBackupFile(List<SafeFileHandle> directories, FileStream stream, string path, int writeOpenError)
    {
        _directories = directories;
        Stream = stream;
        _path = path;
        _writeOpenError = writeOpenError;
    }

    public FileStream Stream { get; }

    public static WindowsBackupFile Open(string root, string path)
    {
        string rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string relativePath = Path.GetRelativePath(rootPath, path);
        // Start at the drive or share. Opening the extraction root by its full name would
        // follow links in its parents and leave those parents free to move during the merge.
        string anchor = Path.GetPathRoot(rootPath)!;
        string parents = rootPath[anchor.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string[] components = Path.Join(parents, relativePath).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Path.IsPathRooted(relativePath) || Array.Exists(components, name => name.Length == 0 || name is "." or ".." || name.Contains(':')))
            throw new InvalidDataException($"The backup \"{path}\" must be inside the extraction directory.");

        var directories = new List<SafeFileHandle>();
        SafeFileHandle? file = null;
        try
        {
            const uint openExisting = 3;
            const uint backupSemantics = 0x02000000;
            const uint openReparsePoint = 0x00200000;
            SafeFileHandle directory = CreateFileW(GetNativeDirectoryPath(anchor), FileListDirectory | FileReadAttributes,
                FileShareRead, IntPtr.Zero, openExisting, backupSemantics | openReparsePoint, IntPtr.Zero);
            directories.Add(directory);
            if (directory.IsInvalid)
                throw OpenError(anchor, Marshal.GetLastWin32Error());
            RequireDirectory(directory, anchor);

            for (int index = 0; index < components.Length - 1; index++)
            {
                directory = OpenRelative(directory, components[index], FileListDirectory | FileReadAttributes,
                    isDirectory: true, out int error) ?? throw OpenError(components[index], error);
                directories.Add(directory);
                RequireDirectory(directory, components[index]);
            }

            string name = components[^1];
            file = OpenRelative(directory, name, GenericRead | GenericWrite, isDirectory: false, out int writeError);
            if (file == null)
            {
                // A merge that adds no lines only needs read access, including on a read-only backup.
                if (writeError is not (5 or 19 or 32)) // Access denied, write protected, sharing violation.
                    throw OpenError(path, writeError);
                file = OpenRelative(directory, name, GenericRead, isDirectory: false, out int readError)
                    ?? throw OpenError(path, readError);
            }

            RequireRegularFile(file, path);
            FileAccess access = writeError == 0 ? FileAccess.ReadWrite : FileAccess.Read;
            var stream = new FileStream(file, access);
            return new WindowsBackupFile(directories, stream, path, writeError);
        }
        catch
        {
            file?.Dispose();
            DisposeDirectories(directories);
            throw;
        }
    }

    private static string GetNativeDirectoryPath(string path)
    {
        // Match the extended-path behavior of the managed file APIs when opening the root.
        if (path.Length < 260 && !path.EndsWith(' ') && !path.EndsWith('.'))
            return path;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            path.StartsWith(@"\??\", StringComparison.Ordinal))
            return path;
        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

    public void ValidateForAppend()
    {
        if (_writeOpenError != 0)
            throw OpenError(_path, _writeOpenError);
        RequireRegularFile(Stream.SafeFileHandle, _path);
    }

    private static void RequireDirectory(SafeFileHandle handle, string path)
    {
        if ((GetAttributes(handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new InvalidDataException($"The backup parent \"{path}\" must be an ordinary directory.");
    }

    private static void RequireRegularFile(SafeFileHandle handle, string path)
    {
        if ((GetAttributes(handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException($"The backup \"{path}\" must be an ordinary file.");

        const int fileStandardInfo = 1;
        if (!GetStandardInfo(handle, fileStandardInfo, out StandardInfo info, (uint)Marshal.SizeOf<StandardInfo>()))
            throw OpenError(path, Marshal.GetLastWin32Error());
        if (info.NumberOfLinks != 1 || info.DeletePending != 0)
            throw new InvalidDataException($"The backup \"{path}\" must have one link and no pending deletion.");
    }

    private static FileAttributes GetAttributes(SafeFileHandle handle)
    {
        const int fileAttributeTagInfo = 9;
        if (!GetAttributeTagInfo(handle, fileAttributeTagInfo, out AttributeTagInfo info, (uint)Marshal.SizeOf<AttributeTagInfo>()))
            throw OpenError("the held backup object", Marshal.GetLastWin32Error());
        return info.Attributes;
    }

    private static SafeFileHandle? OpenRelative(SafeFileHandle parent, string name, uint access, bool isDirectory, out int error)
    {
        const uint caseInsensitive = 0x40;
        const uint synchronize = 0x00100000;
        const uint openReparsePoint = 0x00200000;
        const uint synchronousIoNonAlert = 0x20;
        const uint openDirectory = 1;
        const uint openNonDirectory = 0x40;
        const uint openExisting = 1;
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
                Buffer = buffer
            };
            namePointer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            Marshal.StructureToPtr(unicodeName, namePointer, false);
            var attributes = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = parent.DangerousGetHandle(),
                ObjectName = namePointer,
                Attributes = caseInsensitive
            };

            uint options = openReparsePoint | synchronousIoNonAlert | (isDirectory ? openDirectory : openNonDirectory);
            int status = NtCreateFile(out SafeFileHandle handle, access | synchronize, ref attributes,
                out _, IntPtr.Zero, 0, FileShareRead, openExisting, options, IntPtr.Zero, 0);
            if (status == 0 && !handle.IsInvalid)
            {
                error = 0;
                return handle;
            }

            handle?.Dispose();
            error = status != 0 ? unchecked((int)RtlNtStatusToDosError(status)) : 6;
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(namePointer);
            Marshal.FreeHGlobal(buffer);
            if (retained)
                parent.DangerousRelease();
        }
    }

    private static Exception OpenError(string path, int error)
    {
        string message = $"Cannot access \"{path}\" (Windows error {error}).";
        return error switch
        {
            2 => new FileNotFoundException(message, path),
            3 => new DirectoryNotFoundException(message),
            5 => new UnauthorizedAccessException(message),
            _ => new IOException(message, unchecked((int)0x80070000) | error)
        };
    }

    public void Dispose()
    {
        try
        {
            Stream.Dispose();
        }
        finally
        {
            DisposeDirectories(_directories);
        }
    }

    private static void DisposeDirectories(List<SafeFileHandle> directories)
    {
        for (int index = directories.Count - 1; index >= 0; index--)
            directories[index].Dispose();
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
    private struct StandardInfo
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr securityAttributes,
        uint disposition, uint flags, IntPtr template);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes,
        out IoStatusBlock status, IntPtr allocationSize, uint fileAttributes, uint share, uint disposition,
        uint options, IntPtr extendedAttributes, uint extendedAttributeLength);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint RtlNtStatusToDosError(int status);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAttributeTagInfo(SafeFileHandle handle, int informationClass, out AttributeTagInfo info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetStandardInfo(SafeFileHandle handle, int informationClass, out StandardInfo info, uint size);
}
