using CDPIUI.AddOns.BlockCheck2.Models;

namespace CDPIUI.AddOns.BlockCheck2.Reporting;

/// <summary>
/// Assigns the site lists of an imported report to its targets.
/// </summary>
internal static class BlockCheckReportHostListScope
{
    private const int MaximumTargetListChecks = 1_000_000;
    // Leave room for ordinary site lists and keep their combined input within one ConfigShare resource allowance.
    private const long MaximumInferredSiteListBytes = 32L * 1024L * 1024L;

    public static Dictionary<string, IReadOnlyList<string>> BuildByTarget(
        BlockCheckReport report,
        int maximumTargetListChecks = MaximumTargetListChecks,
        long maximumSiteListBytes = MaximumInferredSiteListBytes)
    {
        bool inferredTextScope = report.Issues.Any(issue =>
            string.Equals(issue.Code, "REPORT_TEXT_SCOPE_INFERRED", StringComparison.Ordinal));
        if (!inferredTextScope)
        {
            return BuildExplicitScope(report, maximumTargetListChecks);
        }
        if (report.Targets.Count == 0)
        {
            return new(StringComparer.Ordinal);
        }

        // The legacy text export omits profile target IDs. Recover the scope from
        // the referenced files when they are still available. A missing file is
        // intentionally not assigned to every target because that would make a
        // manually built config look precise while silently using the wrong list.
        string[] paths = report.Profiles
            .SelectMany(profile => profile.HostListPaths)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        EnsureTargetListBudget((long)report.Targets.Count * paths.Length, maximumTargetListChecks);

        Dictionary<string, HashSet<string>?> domainsByPath = new(StringComparer.OrdinalIgnoreCase);
        long remainingBytes = maximumSiteListBytes;
        foreach (string path in paths)
        {
            domainsByPath.Add(path, TryReadHostList(path, ref remainingBytes));
        }

        return report.Targets.ToDictionary(
            target => target.Id,
            target =>
            {
                string host = BlockCheckTarget.NormalizeHost(target.Host);
                return (IReadOnlyList<string>)domainsByPath
                    .Where(item => item.Value != null && HostMatchesList(host, item.Value))
                    .Select(item => item.Key)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            },
            StringComparer.Ordinal);
    }

    private static Dictionary<string, IReadOnlyList<string>> BuildExplicitScope(
        BlockCheckReport report,
        int maximumTargetListChecks)
    {
        int remainingChecks = maximumTargetListChecks;
        foreach (BlockCheckReportProfile profile in report.Profiles)
        {
            long checks = (long)profile.TargetIds.Count * profile.HostListPaths.Count;
            EnsureTargetListBudget(checks, remainingChecks);
            remainingChecks -= (int)checks;
        }

        // Index the profiles by target ID in report order to avoid a scan of all
        // profiles for each target. A repeated target ID does not repeat a profile.
        ILookup<string, BlockCheckReportProfile> profilesByTarget = report.Profiles
            .Where(profile => profile.HostListPaths.Count > 0)
            .SelectMany(
                profile => profile.TargetIds.Distinct(StringComparer.Ordinal),
                (profile, targetId) => (TargetId: targetId, Profile: profile))
            .ToLookup(item => item.TargetId, item => item.Profile, StringComparer.Ordinal);
        return report.Targets.ToDictionary(
            target => target.Id,
            target => (IReadOnlyList<string>)profilesByTarget[target.Id]
                .SelectMany(profile => profile.HostListPaths)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            StringComparer.Ordinal);
    }

    private static void EnsureTargetListBudget(long checks, int remaining)
    {
        if (checks > remaining)
        {
            throw new InvalidDataException("The BlockCheck2 report exceeds the target site-list check limit.");
        }
    }

    private static HashSet<string>? TryReadHostList(string path, ref long remainingBytes)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            using FileStream input = File.OpenRead(fullPath);
            long length = input.Length;
            if (length > remainingBytes)
            {
                // InvalidDataException propagates to the importer. A missing or unreadable file has no scope.
                throw new InvalidDataException("The BlockCheck2 report exceeds the inferred site-list byte limit.");
            }
            remainingBytes -= length;

            using StreamReader reader = new(input);
            HashSet<string> domains = new(StringComparer.OrdinalIgnoreCase);
            while (reader.ReadLine() is { } source)
            {
                string line = source.Trim().TrimStart('\uFEFF');
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }
                line = line.TrimStart('^').TrimEnd('.');
                if (Uri.TryCreate(line, UriKind.Absolute, out Uri? uri))
                {
                    line = uri.Host;
                }
                string domain = BlockCheckTarget.NormalizeHost(line);
                if (BlockCheckTarget.IsValidHost(domain))
                {
                    domains.Add(domain);
                }
            }
            return domains;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                           ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool HostMatchesList(string candidate, IReadOnlySet<string> domains)
    {
        while (candidate.Length > 0)
        {
            if (domains.Contains(candidate))
            {
                return true;
            }
            int separator = candidate.IndexOf('.');
            candidate = separator < 0 ? string.Empty : candidate[(separator + 1)..];
        }
        return false;
    }
}
