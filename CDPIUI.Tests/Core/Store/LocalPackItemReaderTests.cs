using CDPIUI.Core.Store;
using CDPIUI.Core.Store.Queue;

namespace CDPIUI.Tests.Core.Store;

public sealed class LocalPackItemReaderTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cdpiui-local-pack-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void InvalidManifestRetainsTheInstalledPackAndTheIncomingFiles()
    {
        string itemsDirectory = Path.Combine(_directory, "Items");
        string installed = Path.Combine(itemsDirectory, "ITEM01");
        string incoming = Path.Combine(_directory, "incoming");
        Directory.CreateDirectory(installed);
        Directory.CreateDirectory(incoming);
        File.WriteAllText(Path.Combine(installed, "settings.txt"), "installed settings");
        File.WriteAllText(Path.Combine(incoming, "init.json"), "null");
        File.WriteAllText(Path.Combine(incoming, "settings.txt"), "incoming settings");
        var request = new QueueItemModel("ITEM01", "test", cleanDirectoryBeforeInstalling: true, packFilePath: incoming);

        var result = LocalPackItemReader.Prepare(request, _ => null, itemsDirectory);

        Assert.False(result.Success);
        Assert.Equal("ERR_STORE_PACK_NOT_SUPPORTED_TYPE", result.Error.ErrorCode);
        Assert.Equal("installed settings", File.ReadAllText(Path.Combine(installed, "settings.txt")));
        Assert.Equal("incoming settings", File.ReadAllText(Path.Combine(incoming, "settings.txt")));
    }

    [Fact]
    public void CancellationRetainsTheInstalledPackAndTheIncomingFiles()
    {
        string itemsDirectory = Path.Combine(_directory, "Items");
        string installed = Path.Combine(itemsDirectory, "ITEM01");
        string incoming = Path.Combine(_directory, "incoming");
        Directory.CreateDirectory(installed);
        Directory.CreateDirectory(incoming);
        File.WriteAllText(Path.Combine(installed, "settings.txt"), "installed settings");
        File.WriteAllText(Path.Combine(incoming, "init.json"), """{"Name":"Example settings","Version":"1.2.3"}""");
        File.WriteAllText(Path.Combine(incoming, "settings.txt"), "incoming settings");
        var request = new QueueItemModel("ITEM01", "test", cleanDirectoryBeforeInstalling: true, packFilePath: incoming);

        var result = LocalPackItemReader.Prepare(request, _ => null, itemsDirectory, new CancellationToken(canceled: true));

        Assert.False(result.Success);
        Assert.Equal("installed settings", File.ReadAllText(Path.Combine(installed, "settings.txt")));
        Assert.Equal("incoming settings", File.ReadAllText(Path.Combine(incoming, "settings.txt")));
    }

    [Fact]
    public void ValidManifestPublishesIntoAMissingItemsDirectory()
    {
        string itemsDirectory = Path.Combine(_directory, "Items");
        string incoming = Path.Combine(_directory, "incoming");
        Directory.CreateDirectory(incoming);
        File.WriteAllText(Path.Combine(incoming, "init.json"), """{"Name":"Example settings","Version":"1.2.3"}""");
        File.WriteAllText(Path.Combine(incoming, "settings.txt"), "incoming settings");
        var request = new QueueItemModel("ITEM01", "test", packFilePath: incoming);

        var result = LocalPackItemReader.Prepare(request, _ => null, itemsDirectory);

        Assert.True(result.Success);
        Assert.Equal("1.2.3", result.Result.Item1);
        Assert.Equal("Example settings", result.Result.Item3.name);
        Assert.Equal("incoming settings", File.ReadAllText(Path.Combine(itemsDirectory, "ITEM01", "settings.txt")));
        Assert.False(Directory.Exists(incoming));
    }
}
