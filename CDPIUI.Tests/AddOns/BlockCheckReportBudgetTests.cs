using CDPIUI.AddOns.BlockCheck2.Models;
using CDPIUI.AddOns.BlockCheck2.Presentation;
using CDPIUI.AddOns.BlockCheck2.Reporting;

namespace CDPIUI.Tests.AddOns;

public sealed class BlockCheckReportBudgetTests
{
    private static readonly BlockCheckReportSerializer Serializer = new();

    [Fact]
    public void CumulativeAttemptLimitCountsOnlyRestoredProbeKinds()
    {
        BlockCheckReport report = new()
        {
            Targets = [Target("one")],
            Probes = [Probe("BASELINE", 2), Probe("strategy", 1), Probe("preset-validation", 4)],
        };
        BlockCheckReport parsed = Serializer.DeserializeJson(Serializer.SerializeJson(report));

        BlockCheckReportValidator.Validate(parsed, maximumRestoredAttempts: 3);
        var exception = Assert.Throws<InvalidDataException>(
            () => BlockCheckReportValidator.Validate(parsed, maximumRestoredAttempts: 2));
        Assert.Equal("The BlockCheck2 report exceeds the total restored probe attempt limit.", exception.Message);
    }

    [Fact]
    public void LegacyProfileTargetChecksAreBoundedBeforeProjection()
    {
        BlockCheckReport report = new()
        {
            RunPreset = BlockCheckRunPreset.Balanced,
            Targets = [Target("one"), Target("two")],
            Profiles = [Profile("TLS", [], [], ["TWO.EXAMPLE"])],
        };
        string text = Serializer.SerializeText(report);

        BlockCheckReport parsed = BlockCheckTextReportParser.Parse(text, maximumProfileTargetChecks: 2);
        Assert.Equal(["imported-target-00002"], parsed.Profiles[0].TargetIds);
        var exception = Assert.Throws<InvalidDataException>(
            () => BlockCheckTextReportParser.Parse(text, maximumProfileTargetChecks: 1));
        Assert.Equal("The BlockCheck2 text report exceeds the profile target check limit.", exception.Message);
    }

    [Fact]
    public void ExplicitSiteListScopePreservesFirstPathAndBoundsTotalAssignments()
    {
        BlockCheckReport report = new()
        {
            Targets = [Target("one"), Target("two")],
            Profiles =
            [
                Profile("First", ["one"], ["Sites.txt", "extra.txt"]),
                Profile("Second", ["one"], ["sites.txt", "last.txt"]),
            ],
        };

        var scopes = BlockCheckReportHostListScope.BuildByTarget(report, maximumTargetListChecks: 4);
        Assert.Equal(["Sites.txt", "extra.txt", "last.txt"], scopes["one"]);
        Assert.Empty(scopes["two"]);
        var exception = Assert.Throws<InvalidDataException>(
            () => BlockCheckReportHostListScope.BuildByTarget(report, maximumTargetListChecks: 3));
        Assert.Equal("The BlockCheck2 report exceeds the target site-list check limit.", exception.Message);
    }

    [Fact]
    public void InferredSiteListScopeChecksDistinctPathsBeforeMatching()
    {
        BlockCheckReport report = new()
        {
            Targets = [Target("one"), Target("two")],
            Profiles = [Profile("TLS", [], ["first.txt", "FIRST.TXT", "other.txt"])],
            Issues = [new(BlockCheckIssueSeverity.Warning, "REPORT_TEXT_SCOPE_INFERRED", "Inferred scope.")],
        };

        var exception = Assert.Throws<InvalidDataException>(
            () => BlockCheckReportHostListScope.BuildByTarget(report, maximumTargetListChecks: 3));
        Assert.Equal("The BlockCheck2 report exceeds the target site-list check limit.", exception.Message);
    }

    private static BlockCheckReportTarget Target(string id) =>
        new(id, id + ".example", "/", BlockCheckProtocol.Tls12, BlockCheckIpVersion.IPv4,
            BlockCheckTransport.Tcp, 443, string.Empty);

    private static BlockCheckReportProbe Probe(string kind, int attempts) =>
        new(kind, 0, string.Empty, "one", attempts, 0, 0d, null, null, [], []);

    private static BlockCheckReportProfile Profile(
        string name, string[] targets, string[] paths, string[]? domains = null) =>
        new(name, BlockCheckIpVersion.IPv4, BlockCheckTransport.Tcp, 443, "tls",
            domains ?? [], paths, "tls-multisplit-1", [], targets);
}
