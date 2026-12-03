using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CDPIUI.AddOns.BlockCheck2.Reporting;

namespace CDPIUI.Helper.AddOns.BlockCheck2;

internal static class BlockCheckReportHistoryReader
{
    internal static async Task<IReadOnlyList<BlockCheckReportHistoryEntry>> LoadAsync(
        Func<string> getDirectory,
        BlockCheckReportSerializer serializer,
        Action<string, Exception> reportWarning,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(getDirectory()))
        {
            return [];
        }

        List<BlockCheckReportHistoryEntry> entries = [];
        foreach (string filePath in Directory.EnumerateFiles(
                     getDirectory(),
                     "*.json",
                     SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                string json = await File.ReadAllTextAsync(filePath, cancellationToken);
                BlockCheckReport report = serializer.DeserializeJson(json)
                    ?? throw new InvalidDataException("The report is empty.");
                FileInfo file = new(filePath);
                entries.Add(new BlockCheckReportHistoryEntry(
                    filePath,
                    report,
                    file.Exists ? file.Length : 0,
                    file.Exists
                        ? new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero)
                        : report.CreatedAtUtc));
            }
            // A damaged or empty report must not hide the rest of the history.
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                reportWarning(filePath, exception);
            }
        }

        return entries
            .OrderByDescending(entry => entry.Report.CreatedAtUtc)
            .ThenByDescending(entry => entry.LastWriteTimeUtc)
            .ToArray();
    }
}
