using System.Text;

namespace CDPIUI.AddOns.BlockCheck2.Reporting;

internal static class BlockCheckReportInput
{
    private const long MaximumReportBytes = 64L * 1024L * 1024L;

    internal static async Task<string> ReadAsync(
        string fullPath,
        long maximumBytes = MaximumReportBytes,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("The BlockCheck2 report was not found.", fullPath);
        }

        // Check and read the same handle. FileShare.Read also excludes writers during the read on Windows.
        using FileStream input = new(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        long length = input.Length;
        if (length <= 0 || length > maximumBytes)
        {
            throw new InvalidDataException("The BlockCheck2 report is empty or exceeds 64 MiB.");
        }

        using StreamReader reader = new(input,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
            detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }
}
