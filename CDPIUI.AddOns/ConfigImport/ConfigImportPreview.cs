namespace CDPIUI.AddOns.ConfigImport;

public sealed record ConfigImportPreviewResult(ConfigImportResult Result, bool TargetWasDetected);

/// <summary>Matches and imports the files selected for one preview.</summary>
public sealed class ConfigImportPreview
{
    private readonly ConfigImportInputReader _input;

    public ConfigImportPreview() : this(ConfigImportInputLimits.Default)
    {
    }

    internal ConfigImportPreview(ConfigImportInputLimits limits)
    {
        _input = new ConfigImportInputReader(limits);
    }

    /// <exception cref="ConfigImportInputLimitException">The selected inputs exceed the preview budget.</exception>
    public ConfigImportPreviewResult Analyze(
        string filePath,
        IReadOnlyList<ConfigImportTarget> targets,
        string requestedTargetId)
    {
        _input.StartSource();
        if (ConfigShare.ConfigShareService.IsSupported(filePath))
        {
            ConfigImportResult shared = ConfigImportService.Import(filePath, null, requestedTargetId, _input);
            return new ConfigImportPreviewResult(shared, targets.Any(target => target.ComponentId == shared.Target.ComponentId));
        }

        IReadOnlyList<ConfigImportTarget> matches = ConfigImportTargetMatcher.FindMatchingTargets(filePath, targets, _input);
        ConfigImportTarget target = ConfigImportService.SelectTarget(targets, matches, requestedTargetId);
        return new ConfigImportPreviewResult(
            ConfigImportService.Import(filePath, target, requestedTargetId, _input),
            matches.Count > 0);
    }
}
