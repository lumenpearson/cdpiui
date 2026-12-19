namespace CDPIUI.Core.Store;

/// <summary>
/// Keeps the acquired files of a first online installation outside its item folder until publication.
/// </summary>
internal sealed class StoreFirstInstallStage(string itemFolder) : IDisposable
{
    private readonly string _itemsDirectory = Path.GetDirectoryName(itemFolder)!;
    private string? _directory;

    public bool IsPublished { get; private set; }
    public bool CanUseExistingFailureCleanup { get; private set; }

    public string CreateStagingDirectory()
    {
        // The tray recognizes packages by the Store/Items path. Stage alongside Items.
        string storeDirectory = Path.GetDirectoryName(_itemsDirectory)!;
        string directory = Path.Combine(storeDirectory, $".install-{Guid.NewGuid():N}");
        if (Path.Exists(directory))
            throw new IOException("The installation staging directory already exists.");

        Directory.CreateDirectory(directory);
        _directory = directory;
        return directory;
    }

    public string CreateCanonicalFolder()
    {
        // A transfer that executes install actions needs the established item path.
        // Reserve it with a move so an unexpected target is never treated as our folder.
        string stagingDirectory = CreateStagingDirectory();
        MoveToCanonicalFolder(stagingDirectory);
        return itemFolder;
    }

    public bool PublishUnlessCancelled(CancellationToken cancellationToken, Action? authorizeMove = null)
    {
        if (cancellationToken.IsCancellationRequested)
            return false;

        if (_directory != null)
        {
            MoveToCanonicalFolder(_directory, authorizeMove);
            IsPublished = true;
        }
        return true;
    }

    private void MoveToCanonicalFolder(string stagingDirectory, Action? authorizeMove = null)
    {
        Directory.CreateDirectory(_itemsDirectory);
        // Move fails if another producer made the target.
        authorizeMove?.Invoke();
        Directory.Move(stagingDirectory, itemFolder);
        _directory = null;
        CanUseExistingFailureCleanup = true;
    }

    public void Dispose()
    {
        if (_directory == null)
            return;

        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Basic.Logger.Instance.CreateWarningLog(
                nameof(StoreHelper), $"Cannot remove installation staging directory {_directory}: {ex.Message}");
        }
        finally
        {
            _directory = null;
        }
    }
}
