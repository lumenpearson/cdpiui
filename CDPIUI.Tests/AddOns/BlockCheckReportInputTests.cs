using System.Text;
using CDPIUI.AddOns.BlockCheck2.Models;
using CDPIUI.AddOns.BlockCheck2.Reporting;

namespace CDPIUI.Tests.AddOns;

public sealed class BlockCheckReportInputTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("cdpiui-report-input-").FullName;

    [Fact]
    public async Task ReportLimitCountsBytesAndPreservesBomDecoding()
    {
        const string contents = "BlockCheck2 report";
        string path = Write("report.txt", contents, Encoding.Unicode);
        long length = new FileInfo(path).Length;

        Assert.Equal(contents, await BlockCheckReportInput.ReadAsync(path, maximumBytes: length));
        await Assert.ThrowsAsync<InvalidDataException>(
            () => BlockCheckReportInput.ReadAsync(path, maximumBytes: length - 1));

        string utf8Path = Write("utf8.txt", "BlockCheck2 résumé", new UTF8Encoding(false));
        Assert.Equal("BlockCheck2 résumé", await BlockCheckReportInput.ReadAsync(utf8Path));
    }

    [Fact]
    public async Task ReportReadPreservesMissingFileAndCancellation()
    {
        string missing = Path.Combine(_directory, "missing.txt");
        var missingError = await Assert.ThrowsAsync<FileNotFoundException>(() => BlockCheckReportInput.ReadAsync(missing));
        Assert.Equal(missing, missingError.FileName);

        string report = Write("report.txt", "BlockCheck2 report", Encoding.UTF8);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => BlockCheckReportInput.ReadAsync(report, cancellationToken: cancellation.Token));
    }

    [Fact]
    public void InferredSiteListBudgetCountsDistinctPathsAndKeepsScope()
    {
        string first = Write("first.txt", "one.example\n", Encoding.Unicode);
        string second = Write("second.txt", "two.example\n", Encoding.UTF8);
        string missing = Path.Combine(_directory, "missing.txt");
        var report = InferredReport([first, first.ToUpperInvariant(), missing, second]);
        long totalBytes = new FileInfo(first).Length + new FileInfo(second).Length;

        var matches = BlockCheckReportHostListScope.BuildByTarget(report, maximumSiteListBytes: totalBytes);
        Assert.Equal([first], matches["one"]);
        Assert.Equal([second], matches["two"]);
        var error = Assert.Throws<InvalidDataException>(() =>
            BlockCheckReportHostListScope.BuildByTarget(report, maximumSiteListBytes: totalBytes - 1));
        Assert.Contains("site-list byte limit", error.Message);
    }

    [Fact]
    public void InferredScopeWithNoTargetsSkipsReadingSiteLists()
    {
        string path = Write("sites.txt", "one.example\n", Encoding.UTF8);

        Assert.Empty(BlockCheckReportHostListScope.BuildByTarget(
            InferredReport([path], includeTargets: false), maximumSiteListBytes: 0));
    }

    public void Dispose()
    {
        foreach (string path in Directory.EnumerateFiles(_directory))
        {
            File.Delete(path);
        }
        Directory.Delete(_directory);
    }

    private string Write(string name, string contents, Encoding encoding)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllText(path, contents, encoding);
        return path;
    }

    private static BlockCheckReport InferredReport(string[] paths, bool includeTargets = true) => new()
    {
        Targets = includeTargets ? [Target("one"), Target("two")] : [],
        Profiles = [new("TLS", BlockCheckIpVersion.IPv4, BlockCheckTransport.Tcp, 443, "tls",
            [], paths, "tls-multisplit-1", [], [])],
        Issues = [new(BlockCheckIssueSeverity.Warning, "REPORT_TEXT_SCOPE_INFERRED", "Inferred scope.")],
    };

    private static BlockCheckReportTarget Target(string id) =>
        new(id, id + ".example", "/", BlockCheckProtocol.Tls12, BlockCheckIpVersion.IPv4,
            BlockCheckTransport.Tcp, 443, string.Empty);
}
