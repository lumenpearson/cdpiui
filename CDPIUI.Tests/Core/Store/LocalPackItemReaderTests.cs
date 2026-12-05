using CDPIUI.Core.Store;
using CDPIUI.Core.Store.Queue;
using VerifiedArchiveSnapshot = CDPIUI.Core.System.VerifiedArchiveSnapshot;
using VerifiedArchiveSource = CDPIUI.Core.System.VerifiedArchiveSource;
using VerifiedArchiveFilePublication = CDPIUI.Core.System.VerifiedArchiveFilePublication;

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

    [Fact]
    public void VerifiedSourceHoldsManifestDuringCatalogCheck()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string incoming = Path.Combine(_directory, "incoming");
        Directory.CreateDirectory(incoming);
        string manifest = Path.Combine(incoming, "init.json");
        File.WriteAllText(manifest, """{"Name":"Verified settings"}""");

        using (VerifiedArchiveSource.Open(incoming))
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(manifest, """{"Name":"Changed settings"}"""));

        File.WriteAllText(manifest, """{"Name":"Changed after release"}""");
        Assert.Contains("Changed after release", File.ReadAllText(manifest));
    }

    [Fact]
    public void VerifiedSnapshotIgnoresLaterManifestAndMemberChanges()
    {
        string itemsDirectory = Path.Combine(_directory, "Items");
        string incoming = Path.Combine(_directory, "incoming");
        Directory.CreateDirectory(incoming);
        File.WriteAllText(
            Path.Combine(incoming, "init.json"),
            """{"Name":"Verified settings","Version":"1.2.3","ExecutableFile":"bin/verified.exe","BeforeInstallActions":"before","AfterInstallActions":"after"}""");
        File.WriteAllText(Path.Combine(incoming, "settings.txt"), "verified settings");

        VerifiedArchiveSnapshot snapshot;
        using (var source = VerifiedArchiveSource.Open(incoming))
            snapshot = source.Seal(Path.Combine(_directory, "verified.snapshot"));

        using (snapshot)
        {
            File.WriteAllText(
                Path.Combine(incoming, "init.json"),
                """{"Name":"Changed settings","ExecutableFile":"bin/changed.exe","BeforeInstallActions":"changed","AfterInstallActions":"changed"}""");
            File.WriteAllText(Path.Combine(incoming, "settings.txt"), "changed settings");
            File.WriteAllText(Path.Combine(incoming, "injected.cmd"), "injected");
            var request = new QueueItemModel("ITEM01", "test")
            {
                VerifiedPack = snapshot,
            };

            var result = LocalPackItemReader.Prepare(request, _ => null, itemsDirectory);

            Assert.True(result.Success);
            Assert.Equal("Verified settings", result.Result.Item3.name);
            Assert.Equal("bin/verified.exe", result.Result.Item3.target_executable_file);
            Assert.Equal("before", result.Result.Item3.before_install_actions);
            Assert.Equal("after", result.Result.Item3.after_install_actions);
            Assert.Equal("verified settings", File.ReadAllText(Path.Combine(itemsDirectory, "ITEM01", "settings.txt")));
            Assert.False(File.Exists(Path.Combine(itemsDirectory, "ITEM01", "injected.cmd")));
        }
    }

    [Fact]
    public void VerifiedPackPublishesManifestAndSettingsFromOneStage()
    {
        string incoming = Path.Combine(_directory, "ordinary-source");
        Directory.CreateDirectory(incoming);
        File.WriteAllText(Path.Combine(incoming, "init.json"), """{"Name":"Ordinary settings","Version":"1.0"}""");
        File.WriteAllText(Path.Combine(incoming, "settings.txt"), "ordinary text");

        using VerifiedArchiveSource source = VerifiedArchiveSource.Open(incoming);
        using VerifiedArchiveSnapshot snapshot = source.Seal(Path.Combine(_directory, "ordinary.snapshot"));
        string itemsDirectory = Path.Combine(_directory, "Items");
        string installed = Path.Combine(itemsDirectory, "ITEM01");
        Directory.CreateDirectory(installed);
        File.WriteAllText(Path.Combine(installed, "previous.txt"), "previous settings");
        var request = new QueueItemModel("ITEM01", "test") { VerifiedPack = snapshot };

        var result = LocalPackItemReader.Prepare(request, _ => null, itemsDirectory);

        Assert.True(result.Success);
        Assert.Equal("Ordinary settings", result.Result.Item3.name);
        Assert.Equal("1.0", result.Result.Item1);
        Assert.Equal("ordinary text", File.ReadAllText(Path.Combine(installed, "settings.txt")));
        Assert.False(File.Exists(Path.Combine(installed, "previous.txt")));
        Assert.Equal(installed, Assert.Single(Directory.EnumerateDirectories(itemsDirectory)));
    }

    [Fact]
    public void VerifiedSnapshotReplacesAnExistingRegularFileAndReleasesItsTemporaryFile()
    {
        string incoming = Path.Combine(_directory, "publish-source");
        string destination = Path.Combine(_directory, "publish-output");
        Directory.CreateDirectory(incoming);
        Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(incoming, "settings.txt"), "verified settings");
        string settings = Path.Combine(destination, "settings.txt");
        File.WriteAllText(settings, "previous settings");
        using VerifiedArchiveSource source = VerifiedArchiveSource.Open(incoming);
        using VerifiedArchiveSnapshot snapshot = source.Seal(Path.Combine(_directory, "publish.snapshot"));

        snapshot.ExtractTo(destination);

        Assert.Equal("verified settings", File.ReadAllText(settings));
        Assert.Equal(settings, Assert.Single(Directory.EnumerateFiles(destination)));
    }

    [Fact]
    public void FailedVerifiedFileWriteRetainsThePreviousFile()
    {
        string destination = Path.Combine(_directory, "ordinary-output");
        Directory.CreateDirectory(destination);
        string settings = Path.Combine(destination, "settings.txt");
        File.WriteAllText(settings, "previous settings");

        Assert.Throws<IOException>(() => VerifiedArchiveFilePublication.Write(destination, settings, stream =>
        {
            stream.Write("ordinary settings"u8);
            throw new IOException("Fixture output failure.");
        }));

        Assert.Equal("previous settings", File.ReadAllText(settings));
        Assert.Equal(settings, Assert.Single(Directory.EnumerateFiles(destination)));
    }

    [Theory]
    [InlineData("ordinary settings", true)]
    [InlineData("separate settings", false)]
    public void PublishedTreeMustMatchTheSealedBytes(string publishedSettings, bool matches)
    {
        string source = Path.Combine(_directory, "ordinary-source");
        string output = Path.Combine(_directory, "ordinary-output");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(source, "settings.txt"), "ordinary settings");
        File.WriteAllText(Path.Combine(output, "settings.txt"), publishedSettings);
        using VerifiedArchiveSource files = VerifiedArchiveSource.Open(source);
        using VerifiedArchiveSnapshot snapshot = files.Seal(Path.Combine(_directory, "ordinary.snapshot"));

        if (matches)
        {
            using var held = snapshot.HoldMatchingTree(output);
            Assert.NotNull(held);
        }
        else
        {
            Assert.Throws<InvalidDataException>(() => snapshot.HoldMatchingTree(output));
        }
    }

    [Fact]
    public void DuplicateVerifiedPackReleasesStageWithoutAnnouncingAnotherQueueItem()
    {
        string incoming = Path.Combine(_directory, "duplicate-source");
        Directory.CreateDirectory(incoming);
        File.WriteAllText(Path.Combine(incoming, "init.json"), """{"Name":"Ordinary settings"}""");
        using VerifiedArchiveSource source = VerifiedArchiveSource.Open(incoming);
        using VerifiedArchiveSnapshot duplicate = source.Seal(Path.Combine(_directory, "duplicate.snapshot"));
        var queue = new QueueManagerService();
        int notifications = 0;
        queue.QueueUpdated += () => notifications++;
        queue.AddItemToQueue("ITEM01");
        string operation = queue.GetCurrentQueueOperationId();
        int beforeDuplicate = notifications;

        queue.AddVerifiedPackToQueue("ITEM01", duplicate);

        Assert.Equal(operation, queue.GetCurrentQueueOperationId());
        Assert.Equal(beforeDuplicate, notifications);
        Assert.Throws<ObjectDisposedException>(() => duplicate.ReadText("init.json"));
    }
}
