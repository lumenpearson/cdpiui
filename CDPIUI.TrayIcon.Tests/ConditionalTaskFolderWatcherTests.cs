using CDPIUI.TrayIcon.ConditionalLaunch;

namespace CDPIUI.TrayIcon.Tests;

public sealed class ConditionalTaskFolderWatcherTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cdpiui-task-watch-").FullName;

    [Fact]
    public void WatcherCanAttachAfterTheFolderReturns()
    {
        string directory = Path.Combine(_root, "ConditionalTasks");
        FileSystemEventHandler changed = (_, _) => { };
        ErrorEventHandler error = (_, _) => { };

        using var missing = ConditionalTaskFolderWatcher.TryCreate(directory, changed, error);
        Assert.Null(missing);
        Assert.False(Directory.Exists(directory));

        Directory.CreateDirectory(directory);
        using (var first = ConditionalTaskFolderWatcher.TryCreate(directory, changed, error))
            Assert.NotNull(first);

        Directory.Delete(directory);
        using var removed = ConditionalTaskFolderWatcher.TryCreate(directory, changed, error);
        Assert.Null(removed);
        Assert.False(Directory.Exists(directory));

        Directory.CreateDirectory(directory);
        using var recovered = ConditionalTaskFolderWatcher.TryCreate(directory, changed, error);
        Assert.NotNull(recovered);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
