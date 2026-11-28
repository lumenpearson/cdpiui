using CDPIUI.Shared.Basic.Filesystem;

namespace CDPIUI.Core.ComponentServices.Helpers.Configuration;

internal sealed class ConfigPackResourceCopy(string targetDirectory)
{
    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
    private readonly Dictionary<string, string> _sourcesByDestination = new(StringComparer.OrdinalIgnoreCase);

    public bool TryAdd(string source, string relativePath)
    {
        if (!ArchivePaths.TryGetDestination(_root, relativePath, out string destination) ||
            Path.EndsInDirectorySeparator(destination))
        {
            return false;
        }

        if (_sourcesByDestination.TryGetValue(destination, out string? earlierSource))
        {
            // The old copy tried to open each source, even if a later pack replaced it.
            using FileStream earlierInput = File.OpenRead(earlierSource);
        }

        // Keep the last source in selection order, then create the destination once.
        _sourcesByDestination[destination] = source;
        return true;
    }

    public async Task CopyAsync()
    {
        foreach (var (destination, source) in _sourcesByDestination)
        {
            EnsureSafeDestination(destination);
            using FileStream input = File.OpenRead(source);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            EnsureSafeDestination(destination);

            using FileStream output = new(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await input.CopyToAsync(output).ConfigureAwait(false);
        }
    }

    // These are path checks. They do not hold the directory open during the copy.
    private void EnsureSafeDestination(string destination)
    {
        const FileAttributes directoryOrLink = FileAttributes.Directory | FileAttributes.ReparsePoint;
        if ((File.GetAttributes(_root) & directoryOrLink) != FileAttributes.Directory ||
            !TrustedPathValidator.IsInside(destination, [_root]))
        {
            throw new IOException($"The resource destination is outside the pack staging directory or follows a link: {destination}");
        }
    }
}
