using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

#if UPDATE_TOOL
namespace Update;
#else
namespace CDPIUI.Shared.Basic.Filesystem;
#endif

/// <summary>
/// Seals the exact update package that passed tray verification. The seal is stored beside the
/// protected staged package and consumed by Update.exe before it accepts the package.
/// </summary>
#if UPDATE_TOOL
internal
#else
public
#endif
static class UpdatePackageSeal
{
    private const string SealSuffix = ".verified";
    private const int Sha256TextLength = 64;
    private const string Hex = "0123456789ABCDEF";

    public static string GetPath(string packagePath) => Path.GetFullPath(packagePath) + SealSuffix;

    public static void Create(string packagePath)
    {
        byte[] digest = Encoding.ASCII.GetBytes(ComputeHash(packagePath));
        using var output = new FileStream(
            GetPath(packagePath), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        output.Write(digest, 0, digest.Length);
        output.Flush(true);
    }

    public static bool TryConsume(string packagePath)
    {
        using var seal = new FileStream(
            GetPath(packagePath),
            FileMode.Open,
            FileAccess.Read,
            FileShare.None,
            4096,
            FileOptions.DeleteOnClose);
        if (seal.Length != Sha256TextLength)
            return false;

        byte[] expectedBytes = new byte[Sha256TextLength];
        int offset = 0;
        while (offset < expectedBytes.Length)
        {
            int read = seal.Read(expectedBytes, offset, expectedBytes.Length - offset);
            if (read == 0)
                return false;
            offset += read;
        }

        string expected = Encoding.ASCII.GetString(expectedBytes);
        return string.Equals(expected, ComputeHash(packagePath), StringComparison.Ordinal);
    }

    private static string ComputeHash(string packagePath)
    {
        using var input = new FileStream(
            Path.GetFullPath(packagePath), FileMode.Open, FileAccess.Read, FileShare.Read);
        using SHA256 sha256 = SHA256.Create();
        byte[] digest = sha256.ComputeHash(input);
        var text = new char[digest.Length * 2];
        for (int index = 0; index < digest.Length; index++)
        {
            text[index * 2] = Hex[digest[index] >> 4];
            text[index * 2 + 1] = Hex[digest[index] & 0x0F];
        }
        return new string(text);
    }
}
