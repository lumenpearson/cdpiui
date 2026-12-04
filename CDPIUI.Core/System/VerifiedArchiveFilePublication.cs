using System.Runtime.InteropServices;
using System.Text;
using CDPIUI.Shared.Basic.Filesystem;
using CDPIUI.Shared.Security;
using Microsoft.Win32.SafeHandles;

namespace CDPIUI.Core.System;

internal static class VerifiedArchiveFilePublication
{
    private const uint GenericWrite = 0x40000000;
    private const uint DeleteAccess = 0x00010000;
    private const uint CreateNew = 1;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint NormalAttributes = 0x80;
    private const int FileRenameInformation = 10;
    private const int FileDispositionInfo = 4;

    public static void Write(string root, string destination, Action<Stream> write)
    {
        string directory = Path.GetDirectoryName(destination)!;
        string temporary = Path.Combine(directory, $".verified-{Guid.NewGuid():N}.tmp");
        using var parents = ExecutableLease.CreateEmpty();
        if (OperatingSystem.IsWindows())
        {
            parents.HoldDirectoryPath(directory);
            ArchivePaths.EnsureNoReparsePoints(root, destination);
            WriteWindows(temporary, destination, write);
        }
        else
        {
            WritePortable(root, temporary, destination, write);
        }
    }

    private static void WriteWindows(string temporary, string destination, Action<Stream> write)
    {
        using SafeFileHandle handle = CreateFileW(NativePath(temporary), GenericWrite | DeleteAccess, 0,
            IntPtr.Zero, CreateNew, OpenReparsePoint | NormalAttributes, IntPtr.Zero);
        if (handle.IsInvalid)
            throw WindowsError("Cannot create a verified archive member.");

        bool published = false;
        using var stream = new FileStream(handle, FileAccess.Write);
        try
        {
            write(stream);
            stream.Flush(flushToDisk: true);
            Rename(handle, Path.GetFileName(destination));
            published = true;
        }
        finally
        {
            // Cleanup follows the staged file handle as well. It cannot delete a different object at the old name.
            byte deleteFile = 1;
            if (!published && !SetFileInformationByHandle(handle, FileDispositionInfo, ref deleteFile, 1))
            {
                Basic.Logger.Instance.CreateWarningLog(nameof(VerifiedArchiveFilePublication),
                    $"Cannot remove verified archive staging file '{temporary}'.");
            }
        }
    }

    private static void Rename(SafeFileHandle handle, string fileName)
    {
        byte[] name = Encoding.Unicode.GetBytes(fileName);
        int nameOffset = Marshal.OffsetOf<RenameInformation>(nameof(RenameInformation.FirstCharacter)).ToInt32();
        int size = checked(Marshal.SizeOf<RenameInformation>() + name.Length);
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            // A leaf and no RootDirectory rename the handle in its current directory. Passing a full
            // path instead asks Windows to reopen the directory, which the retained parent disallows.
            var information = new RenameInformation { ReplaceIfExists = 1, NameLength = checked((uint)name.Length) };
            Marshal.StructureToPtr(information, buffer, fDeleteOld: false);
            Marshal.Copy(name, 0, IntPtr.Add(buffer, nameOffset), name.Length);
            Marshal.WriteInt16(buffer, nameOffset + name.Length, 0);
            int status = NtSetInformationFile(handle, out _, buffer, checked((uint)size), FileRenameInformation);
            if (status < 0)
                throw new IOException($"Cannot publish the held verified archive member. Windows status 0x{status:X8}.");
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void WritePortable(string root, string temporary, string destination, Action<Stream> write)
    {
        bool ownsTemporary = false;
        try
        {
            ArchivePaths.EnsureNoReparsePoints(root, temporary);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemporary = true;
                write(stream);
            }
            ArchivePaths.EnsureNoReparsePoints(root, destination);
            File.Move(temporary, destination, overwrite: true);
            ownsTemporary = false;
        }
        finally
        {
            if (ownsTemporary)
            {
                try { File.Delete(temporary); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Basic.Logger.Instance.CreateWarningLog(nameof(VerifiedArchiveFilePublication),
                        $"Cannot remove verified archive staging file '{temporary}': {exception.Message}");
                }
            }
        }
    }

    private static IOException WindowsError(string message)
    {
        int error = Marshal.GetLastWin32Error();
        int result = Marshal.GetHRForLastWin32Error();
        return new IOException($"{message} Windows error {error}.", result);
    }

    private static string NativePath(string path) => path.Length < 260 || path.StartsWith(@"\\?\", StringComparison.Ordinal)
        ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    [StructLayout(LayoutKind.Sequential)]
    private struct RenameInformation
    {
        public uint ReplaceIfExists;
        public IntPtr RootDirectory;
        public uint NameLength;
        public ushort FirstCharacter;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public UIntPtr Information;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flags, IntPtr template);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatusBlock status,
        IntPtr information, uint size, int informationClass);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, ref byte information, uint size);
}
