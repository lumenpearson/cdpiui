using CDPIUI.Core.Store;

namespace CDPIUI.Tests.Core.Store;

public sealed class StoreItemFolderRemovalTests : IDisposable
{
    private readonly string _scratch = Directory.CreateTempSubdirectory("cdpiui-item-removal-").FullName;

    [Fact]
    public async Task AFolderThatWasRemovedOrIsAlreadyMissingReportsSuccess()
    {
        string directory = Directory.CreateDirectory(Path.Combine(_scratch, "item")).FullName;
        await File.WriteAllTextAsync(Path.Combine(directory, "readme.txt"), "fixture data");

        Assert.True(await StoreItemFolders.TryDeleteItemDirectoryAsync(directory));
        Assert.False(Directory.Exists(directory));
        Assert.True(await StoreItemFolders.TryDeleteItemDirectoryAsync(directory));
    }

    [Fact]
    public async Task AFileInUseKeepsRemovalFromReportingSuccessOnWindows()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string directory = Directory.CreateDirectory(Path.Combine(_scratch, "item")).FullName;
        string file = Path.Combine(directory, "readme.txt");
        await File.WriteAllTextAsync(file, "fixture data");

        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.False(await StoreItemFolders.TryDeleteItemDirectoryAsync(directory));
            Assert.True(File.Exists(file));
        }
    }

    public void Dispose() => Directory.Delete(_scratch, recursive: true);
}
