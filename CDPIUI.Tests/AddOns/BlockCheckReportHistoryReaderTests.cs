using CDPIUI.AddOns.BlockCheck2.Reporting;
using CDPIUI.Helper.AddOns.BlockCheck2;

namespace CDPIUI.Tests.AddOns;

public sealed class BlockCheckReportHistoryReaderTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("cdpiui-report-history-").FullName;
    private readonly BlockCheckReportSerializer _serializer = new();
    private readonly List<(string Path, Exception Error)> _warnings = [];

    [Fact]
    public async Task MissingAndEmptyDirectoriesReturnEmptyEvenWithCancellationRequested()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        string missingDirectory = Path.Combine(_directory, "missing");

        Assert.Empty(await ReadAsync(missingDirectory, cancellation.Token));
        Assert.Empty(await ReadAsync(_directory, cancellation.Token));
        Assert.Empty(_warnings);
    }

    [Fact]
    public async Task LoadReadsOnlyTopLevelJsonAndPreservesEntryMetadata()
    {
        var created = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var written = created.AddDays(1);
        string path = WriteReport("history.json", created, written);
        WriteReport("ignored.txt", created, written);
        Directory.CreateDirectory(Path.Combine(_directory, "nested"));
        WriteReport(Path.Combine("nested", "ignored.json"), created, written);

        var entry = Assert.Single(await ReadAsync(_directory));

        Assert.Equal(path, entry.FilePath);
        Assert.Equal(new FileInfo(path).Length, entry.FileSize);
        Assert.Equal(written, entry.LastWriteTimeUtc);
        Assert.Equal(TimeSpan.Zero, entry.LastWriteTimeUtc.Offset);
        Assert.Equal(created, entry.Report.CreatedAtUtc);
        Assert.True(entry.Report.Success);
        Assert.Empty(_warnings);
    }

    [Fact]
    public async Task EmptyAndMalformedFilesAreReportedWithoutLosingValidEntries()
    {
        var date = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        string first = WriteReport("first.json", date, date);
        string second = WriteReport("second.json", date.AddDays(1), date);
        string empty = Path.Combine(_directory, "empty.json");
        string malformed = Path.Combine(_directory, "malformed.json");
        File.WriteAllText(empty, string.Empty);
        File.WriteAllText(malformed, "{");

        var entries = await ReadAsync(_directory);

        Assert.Equal([second, first], entries.Select(entry => entry.FilePath));
        Assert.Equal(2, _warnings.Count);
        Assert.Contains(_warnings, warning => warning.Path == empty && warning.Error is ArgumentException);
        var malformedWarning = Assert.Single(_warnings, warning => warning.Path == malformed);
        Assert.IsType<InvalidDataException>(malformedWarning.Error);
        Assert.Equal("The file is not a valid BlockCheck2 JSON report.", malformedWarning.Error.Message);
    }

    [Fact]
    public async Task LoadSortsByCreationTimeThenLastWriteTimeDescending()
    {
        var date = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        string olderReport = WriteReport("old.json", date, date.AddDays(5));
        string olderWrite = WriteReport("first.json", date.AddDays(1), date.AddDays(2));
        string newerWrite = WriteReport("second.json", date.AddDays(1), date.AddDays(3));

        var entries = await ReadAsync(_directory);

        Assert.Equal([newerWrite, olderWrite, olderReport], entries.Select(entry => entry.FilePath));
        Assert.Empty(_warnings);
    }

    [Fact]
    public async Task CancellationIsReportedByTheTaskBeforeReadingTheFirstFile()
    {
        File.WriteAllText(Path.Combine(_directory, "empty.json"), string.Empty);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Task<IReadOnlyList<BlockCheckReportHistoryEntry>> reading = ReadAsync(_directory, cancellation.Token);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Empty(_warnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationInAWarningIsCheckedOnlyBeforeTheNextFile(bool hasNextFile)
    {
        File.WriteAllText(Path.Combine(_directory, "one.json"), string.Empty);
        if (hasNextFile)
        {
            File.WriteAllText(Path.Combine(_directory, "two.json"), string.Empty);
        }

        using var cancellation = new CancellationTokenSource();
        var reading = BlockCheckReportHistoryReader.LoadAsync(
            () => _directory,
            _serializer,
            (path, error) =>
            {
                _warnings.Add((path, error));
                cancellation.Cancel();
            },
            cancellation.Token);

        if (hasNextFile)
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
            Assert.Equal(cancellation.Token, error.CancellationToken);
        }
        else
        {
            Assert.Empty(await reading);
        }
        Assert.Single(_warnings);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private Task<IReadOnlyList<BlockCheckReportHistoryEntry>> ReadAsync(
        string directory,
        CancellationToken cancellationToken = default) =>
        BlockCheckReportHistoryReader.LoadAsync(
            () => directory, _serializer, (path, error) => _warnings.Add((path, error)), cancellationToken);

    private string WriteReport(string name, DateTimeOffset created, DateTimeOffset written)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllText(path, _serializer.SerializeJson(new BlockCheckReport
        {
            CreatedAtUtc = created,
            Success = true,
        }));
        File.SetLastWriteTimeUtc(path, written.UtcDateTime);
        return path;
    }
}
