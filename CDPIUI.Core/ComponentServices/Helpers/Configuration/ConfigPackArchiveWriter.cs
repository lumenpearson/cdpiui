using System.IO.Compression;

namespace CDPIUI.Core.ComponentServices.Helpers.Configuration;

internal static class ConfigPackArchiveWriter
{
    internal static void Write(string sourceDirectory, string destination)
    {
        string fullPath = Path.GetFullPath(destination);
        string directory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(directory);

        string temporaryPath = Path.Combine(directory, $".cdpiui-pack-{Guid.NewGuid():N}.tmp");
        var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            {
                ZipFile.CreateFromDirectory(sourceDirectory, output, CompressionLevel.Optimal, includeBaseDirectory: false);
            }

            File.Move(temporaryPath, fullPath, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // Keep the write or publication error as the result of the export.
            }

            throw;
        }
    }
}
