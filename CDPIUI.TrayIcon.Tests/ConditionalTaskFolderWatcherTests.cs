using CDPIUI.TrayIcon.ConditionalLaunch;

namespace CDPIUI.TrayIcon.Tests;

public sealed class ConditionalTaskFolderWatcherTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cdpiui-task-watch-").FullName;

    [Fact]
    public void ExplicitReloadRebindsTheSamePathAndAbsenceClearsTheWatcher()
    {
        string directory = Path.Combine(_root, "ConditionalTasks");
        FileSystemEventHandler changed = (_, _) => { };
        ErrorEventHandler error = (_, _) => { };
        ConditionalTaskFolderWatcher? watcher = null;

        try
        {
            ConditionalTaskFolderWatcher.Rebind(ref watcher, directory, changed, error);
            Assert.Null(watcher);
            Assert.False(Directory.Exists(directory));

            Directory.CreateDirectory(directory);
            ConditionalTaskFolderWatcher.Rebind(ref watcher, directory, changed, error);
            var first = Assert.IsType<ConditionalTaskFolderWatcher>(watcher);

            Directory.Move(directory, Path.Combine(_root, "OriginalTasks"));
            Directory.CreateDirectory(directory);
            ConditionalTaskFolderWatcher.Rebind(ref watcher, directory, changed, error, recreateWatcher: true);
            Assert.NotNull(watcher);
            Assert.NotSame(first, watcher);

            Directory.Move(directory, Path.Combine(_root, "ReplacedTasks"));
            ConditionalTaskFolderWatcher.Rebind(ref watcher, directory, changed, error);
            Assert.Null(watcher);
            Assert.False(Directory.Exists(directory));

            Directory.CreateDirectory(directory);
            ConditionalTaskFolderWatcher.Rebind(ref watcher, directory, changed, error);
            Assert.NotNull(watcher);
        }
        finally
        {
            watcher?.Dispose();
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
