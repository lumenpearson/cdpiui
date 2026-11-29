using CDPIUI.Shared.ConditionalLaunch;

namespace CDPIUI.TrayIcon.ConditionalLaunch;

/// <summary>
/// Watches the task files of a folder and reports every change and every watcher failure.
/// </summary>
internal sealed class ConditionalTaskFolderWatcher : IDisposable
{
    private readonly FileSystemWatcher _watcher;
    private readonly FileSystemEventHandler _changed;
    private readonly RenamedEventHandler _renamed;
    private readonly ErrorEventHandler _error;

    public static bool Rebind(
        ref ConditionalTaskFolderWatcher? watcher,
        string directory,
        FileSystemEventHandler changed,
        ErrorEventHandler error,
        bool recreateWatcher = false)
    {
        if (!recreateWatcher && watcher != null &&
            string.Equals(watcher._watcher.Path, directory, StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(directory))
        {
            return false;
        }

        var previous = watcher;
        watcher = null;
        previous?.Dispose();
        watcher = TryCreate(directory, changed, error);
        return true;
    }

    private static ConditionalTaskFolderWatcher? TryCreate(
        string directory,
        FileSystemEventHandler changed,
        ErrorEventHandler error)
    {
        if (!Directory.Exists(directory))
            return null;

        try
        {
            return new ConditionalTaskFolderWatcher(directory, changed, error);
        }
        catch (Exception ex) when (
            (ex is ArgumentException or FileNotFoundException or DirectoryNotFoundException) &&
            !Directory.Exists(directory))
        {
            // The directory can disappear between the existence check and the watcher open.
            return null;
        }
    }

    private ConditionalTaskFolderWatcher(
        string directory,
        FileSystemEventHandler changed,
        ErrorEventHandler error)
    {
        _changed = changed;
        _renamed = new RenamedEventHandler(changed);
        _error = error;
        _watcher = new FileSystemWatcher(
            directory,
            $"*{ConditionalTaskFileService.FileExtension}")
        {
            NotifyFilter = NotifyFilters.FileName |
                           NotifyFilters.LastWrite |
                           NotifyFilters.CreationTime,
            EnableRaisingEvents = true
        };
        _watcher.Changed += _changed;
        _watcher.Created += _changed;
        _watcher.Deleted += _changed;
        _watcher.Renamed += _renamed;
        _watcher.Error += _error;
    }

    public void Dispose()
    {
        _watcher.EnableRaisingEvents = false;
        _watcher.Changed -= _changed;
        _watcher.Created -= _changed;
        _watcher.Deleted -= _changed;
        _watcher.Renamed -= _renamed;
        _watcher.Error -= _error;
        _watcher.Dispose();
    }
}
