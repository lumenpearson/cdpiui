using CDPIUI.Shared;

namespace CDPIUI.Core.Store.Database;

/// <summary>Resolves existing item directories after the application data directory moves.</summary>
internal sealed class StoreItemPathResolver
{
    private readonly string _dataDirectory;
    private readonly string _itemsDirectory;
    private readonly string _dataPrefix;

    public StoreItemPathResolver(string dataDirectory, string itemsDirectory)
    {
        _dataDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
        _itemsDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(itemsDirectory));
        _dataPrefix = Path.EndsInDirectorySeparator(_dataDirectory)
            ? _dataDirectory
            : _dataDirectory + Path.DirectorySeparatorChar;
    }

    public string? Resolve(string? id, string? storedDirectory, Func<string, bool>? directoryExists = null)
    {
        directoryExists ??= Directory.Exists;

        // The application update record is intentionally registered at the data root.
        if (id == SharedConstants.ApplicationStoreId)
            return directoryExists(_dataDirectory) ? _dataDirectory : null;

        if (id == SharedConstants.LocalUserItemsId)
            return ResolveItemFolder(id, directoryExists);

        string? absolute = NormalizeAbsolutePath(storedDirectory);
        if (absolute != null && IsWithinDataDirectory(absolute) && directoryExists(absolute))
            return absolute;

        string? folderName = string.IsNullOrWhiteSpace(storedDirectory)
            ? id
            : Path.GetFileName((absolute ?? storedDirectory).TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return ResolveItemFolder(folderName, directoryExists);
    }

    private string? ResolveItemFolder(string? folderName, Func<string, bool> directoryExists)
    {
        if (string.IsNullOrWhiteSpace(folderName) || folderName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return null;

        string? path = NormalizeAbsolutePath(Path.Combine(_itemsDirectory, folderName));
        return path != null && IsWithinDataDirectory(path) &&
            string.Equals(Path.GetDirectoryName(path), _itemsDirectory, StringComparison.OrdinalIgnoreCase) &&
            directoryExists(path)
            ? path
            : null;
    }

    private bool IsWithinDataDirectory(string path) =>
        path.Length > _dataDirectory.Length && path.StartsWith(_dataPrefix, StringComparison.OrdinalIgnoreCase);

    private static string? NormalizeAbsolutePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return null;

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }
}
