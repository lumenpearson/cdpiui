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
        for (bool retried = false; ; retried = true)
        {
            if (!Directory.Exists(directory))
                return null;

            try
            {
                return new ConditionalTaskFolderWatcher(directory, changed, error);
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception ex) when (ex is ArgumentException or FileNotFoundException)
            {
                // A folder can disappear and return while the watcher opens it.
                if (!retried)
                    continue;
                if (!Directory.Exists(directory))
                    return null;
                throw;
            }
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
                           NotifyFilters.CreationTime
        };
        _watcher.Changed += _changed;
        _watcher.Created += _changed;
        _watcher.Deleted += _changed;
        _watcher.Renamed += _renamed;
        _watcher.Error += _error;

        try
        {
            _watcher.EnableRaisingEvents = true;
        }
        catch
        {
            _watcher.Dispose();
            throw;
        }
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
