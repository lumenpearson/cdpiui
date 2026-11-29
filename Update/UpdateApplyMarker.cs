using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Update;

/// <summary>Records that an update entered the installed-file apply phase.</summary>
internal sealed class UpdateApplyMarker : IDisposable
{
    private const uint GenericWrite = 0x40000000;
    private const uint DeleteAccess = 0x00010000;
    private const uint CreateNew = 1;
    private const uint OpenReparsePoint = 0x00200000;
    private const int FileDispositionInfo = 4;

    private readonly FileStream _stream;

    private UpdateApplyMarker(FileStream stream) => _stream = stream;

    internal static UpdateApplyMarker Create(string path)
    {
        SafeFileHandle handle = CreateFileW(ToNativePath(path), GenericWrite | DeleteAccess,
            0, IntPtr.Zero, CreateNew, OpenReparsePoint, IntPtr.Zero);
        FileStream stream = null;
        try
        {
            if (handle.IsInvalid)
                throw new IOException($"Cannot create the update marker {path}.", Marshal.GetHRForLastWin32Error());

            stream = new FileStream(handle, FileAccess.Write);
            stream.Write("CDPIUI apply in progress\r\n"u8);
            stream.Flush(flushToDisk: true);
            return new UpdateApplyMarker(stream);
        }
        catch
        {
            if (stream == null)
                handle.Dispose();
            else
                stream.Dispose();
            throw;
        }
    }

    internal void MarkComplete()
    {
        // Delete the opened file when its handle closes. A later path lookup could name a different file.
        byte deleteFile = 1;
        if (!SetFileInformationByHandle(_stream.SafeFileHandle, FileDispositionInfo, ref deleteFile, sizeof(byte)))
            throw new IOException("Cannot remove the completed update marker.", Marshal.GetHRForLastWin32Error());
    }

    public void Dispose() => _stream.Dispose();

    private static string ToNativePath(string path)
    {
        if (path.Length < 260 || path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            path.StartsWith(@"\??\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return path;

        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path.Substring(2) : @"\\?\" + path;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint sharing, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass,
        ref byte information, uint size);
}
