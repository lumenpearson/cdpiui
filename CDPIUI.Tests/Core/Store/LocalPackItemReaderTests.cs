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

        using var publication = new StoreItemFolders.LocalPackPublication(request);
        var result = LocalPackItemReader.Prepare(request, _ => null, itemsDirectory, publication);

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

        using var publication = new StoreItemFolders.LocalPackPublication(request);
        var result = LocalPackItemReader.Prepare(request, _ => null, itemsDirectory, publication, new CancellationToken(canceled: true));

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

        using var publication = new StoreItemFolders.LocalPackPublication(request);
        var result = LocalPackItemReader.Prepare(request, _ => null, itemsDirectory, publication);

        Assert.True(result.Success);
        publication.Commit();
        Assert.Equal("1.2.3", result.Result.Item1);
        Assert.Equal("Example settings", result.Result.Item3.name);
        Assert.Equal("incoming settings", File.ReadAllText(Path.Combine(itemsDirectory, "ITEM01", "settings.txt")));
        Assert.False(Directory.Exists(incoming));
    }

    [Fact]
    public void CancellingAnAnnouncedPreviewBeforeTheWorkerStartsReleasesOnlyItsScratchFolder()
    {
        string source = Directory.CreateDirectory(Path.Combine(_directory, "unsigned")).FullName;
        File.WriteAllText(Path.Combine(source, "init.json"), """{"StoreId":"ITEM01"}""");
        var queue = new QueueManagerService();
        using var preview = new LocalPackPreview(new LocalItemInitModel { StoreId = "ITEM01" }, source, null);
        var started = new List<string>();
        queue.ProcessItem += item => started.Add(item.OperationId);
        bool removed = false;
        queue.QueueUpdated += () =>
        {
            if (!removed && queue.GetCurrentQueueOperationId() == preview.OperationId)
            {
                removed = true;
                Assert.True(queue.RemoveItemFromQueue("ITEM01", preview.OperationId));
            }
        };

        Assert.True(preview.TryEnqueue(queue, CancellationToken.None));

        Assert.True(removed);
        Assert.Empty(started);
        Assert.Null(queue.CurrentDownloadingItem);
        Assert.False(Directory.Exists(source));
    }

    [Fact]
    public void CancellingAnActiveItemCannotCancelTheNextOperationDuringCallbacks()
    {
        var queue = new QueueManagerService();
        queue.AddItemToQueue("FIRST");
        queue.AddItemToQueue("SECOND");
        var first = Assert.IsType<QueueItemModel>(queue.CurrentDownloadingItem);
        using var registration = first.OperationSource.Token.Register(() =>
        {
            queue.CompleteCurrent(first);
            queue.TryProcessNext();
        });
        QueueItemModel? cancelled = null;
        queue.ItemRemovedFromQueue += item => cancelled = item;

        Assert.True(queue.RemoveItemFromQueue(first.ItemId, first.OperationId));

        Assert.Same(first, cancelled);
        var second = Assert.IsType<QueueItemModel>(queue.CurrentDownloadingItem);
        Assert.Equal("SECOND", second.ItemId);
        Assert.False(second.OperationSource.IsCancellationRequested);
        Assert.False(queue.RemoveItemFromQueue(second.ItemId, first.OperationId));
        queue.CompleteCurrent(second);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WorkerExitBeforePromotionReleasesOnlyOwnedPreviewFolders(bool owned)
    {
        string source = Directory.CreateDirectory(Path.Combine(_directory, "unsigned")).FullName;
        File.WriteAllText(Path.Combine(source, "init.json"), """{"StoreId":"OTHER"}""");
        var queue = new QueueManagerService();
        var request = new QueueItemModel("ITEM01", "selected", packFilePath: source) { OwnsPreviewFolder = owned };
        Assert.True(queue.TryEnqueue(request));
        Assert.True(queue.RemoveItemFromQueue(request.ItemId, request.OperationId));
        queue.CompleteCurrent(request);
        Assert.Equal(!owned, Directory.Exists(source));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void VerifiedPublicationKeepsPreviousFilesUntilRegistrationAndDeclinesLateCancellation(bool registered)
    {
        string source = Directory.CreateDirectory(Path.Combine(_directory, "selected")).FullName;
        string items = Directory.CreateDirectory(Path.Combine(_directory, "items")).FullName;
        string installed = Directory.CreateDirectory(Path.Combine(items, "ITEM01")).FullName;
        File.WriteAllText(Path.Combine(installed, "settings.txt"), "old settings");
        File.WriteAllText(Path.Combine(source, "init.json"), """{"StoreId":"ITEM01"}""");
        File.WriteAllText(Path.Combine(source, "settings.txt"), "new settings");
        using VerifiedArchiveSource files = VerifiedArchiveSource.Open(source);
        using VerifiedArchiveSnapshot snapshot = files.Seal(Path.Combine(_directory, "selected.snapshot"));
        var queue = new QueueManagerService();
        var request = new QueueItemModel("ITEM01", "operation") { VerifiedPack = snapshot };
        Assert.True(queue.TryEnqueue(request));
        using (var publication = new StoreItemFolders.LocalPackPublication(request))
        {
            Assert.True(LocalPackItemReader.Prepare(request, _ => null, items, publication, request.OperationSource.Token).Success);
            string prior = Assert.Single(Directory.EnumerateDirectories(items, "ITEM01.previous-*"));
            Assert.Equal("old settings", File.ReadAllText(Path.Combine(prior, "settings.txt")));
            Assert.False(queue.RemoveItemFromQueue(request.ItemId, request.OperationId));
            Assert.False(request.OperationSource.IsCancellationRequested);
            if (registered)
                publication.Commit();
        }
        queue.CompleteCurrent(request);

        Assert.Equal(registered ? "new settings" : "old settings", File.ReadAllText(Path.Combine(installed, "settings.txt")));
        Assert.Empty(Directory.EnumerateDirectories(items, "ITEM01.previous-*"));
        Assert.Equal(registered ? 0 : 1, Directory.EnumerateDirectories(items, "ITEM01.unverified-*").Count());
    }

    [Fact]
    public void CancellationImmediatelyBeforePromotionLeavesBothFoldersInPlace()
    {
        string prior = Directory.CreateDirectory(Path.Combine(_directory, "installed")).FullName;
        string incoming = Directory.CreateDirectory(Path.Combine(_directory, "incoming")).FullName;
        File.WriteAllText(Path.Combine(prior, "settings.txt"), "original");
        File.WriteAllText(Path.Combine(incoming, "settings.txt"), "new");
        var queue = new QueueManagerService();
        var request = new QueueItemModel("ITEM01", "operation", packFilePath: incoming);
        Assert.True(queue.TryEnqueue(request));
        using var publication = new StoreItemFolders.LocalPackPublication(request);
        Assert.True(queue.RemoveItemFromQueue(request.ItemId, request.OperationId));
        Assert.False(publication.TryPromote(prior, incoming, request.OperationSource.Token));
        queue.CompleteCurrent(request);
        Assert.Equal("original", File.ReadAllText(Path.Combine(prior, "settings.txt")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(incoming, "settings.txt")));
    }

    [Fact]
    public void CancelOnlyRemovesTheSelectedWaitingPack()
    {
        string source = Directory.CreateDirectory(Path.Combine(_directory, "selected")).FullName;
        File.WriteAllText(Path.Combine(source, "init.json"), """{"StoreId":"ITEM01"}""");
        using VerifiedArchiveSource files = VerifiedArchiveSource.Open(source);
        using VerifiedArchiveSnapshot snapshot = files.Seal(Path.Combine(_directory, "selected.snapshot"));
        using var preview = new LocalPackPreview(new LocalItemInitModel { StoreId = "ITEM01" }, source, snapshot);
        var queue = new QueueManagerService();
        queue.AddItemToQueue("OTHER");
        Assert.True(preview.TryEnqueue(queue, CancellationToken.None));
        Assert.False(queue.RemoveItemFromQueue("ITEM01", "another operation"));
        Assert.Equal(preview.OperationId, Assert.Single(queue.GetQueue()).OperationId);
        Assert.True(queue.RemoveItemFromQueue("ITEM01", preview.OperationId));
        Assert.Empty(queue.GetQueue());
        Assert.Throws<ObjectDisposedException>(() => snapshot.ReadText("init.json"));
        Assert.Equal("OTHER", queue.CurrentDownloadingItem?.ItemId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AbandonedOrCancelledSelectionReleasesItsSnapshot(bool cancel)
    {
        string source = Directory.CreateDirectory(Path.Combine(_directory, "selected")).FullName;
        File.WriteAllText(Path.Combine(source, "init.json"), """{"StoreId":"ITEM01"}""");
        using VerifiedArchiveSource files = VerifiedArchiveSource.Open(source);
        using VerifiedArchiveSnapshot snapshot = files.Seal(Path.Combine(_directory, "selected.snapshot"));
        using var preview = new LocalPackPreview(new LocalItemInitModel { StoreId = "ITEM01" }, source, snapshot);
        var queue = new QueueManagerService();
        if (cancel)
            Assert.False(preview.TryEnqueue(queue, new CancellationToken(canceled: true)));
        else
            preview.Dispose();
        Assert.Throws<ObjectDisposedException>(() => snapshot.ReadText("init.json"));
        Assert.False(preview.TryEnqueue(queue, CancellationToken.None));
        Assert.Null(queue.CurrentDownloadingItem);
    }

    [Fact]
    public void UnsignedPreviewOwnsOnlyItsScratchFolderAndCarriesNoInstallPrivileges()
    {
        string source = Directory.CreateDirectory(Path.Combine(_directory, "unsigned")).FullName;
        File.WriteAllText(Path.Combine(source, "init.json"),
            """{"StoreId":"ITEM01","ExecutableFile":"ignored.exe","BeforeInstallActions":"ignored"}""");
        var queue = new QueueManagerService();
        using var preview = new LocalPackPreview(new LocalItemInitModel { StoreId = "ITEM01" }, source, null);
        Assert.True(preview.TryEnqueue(queue, CancellationToken.None));
        preview.Dispose();
        var request = Assert.IsType<QueueItemModel>(queue.CurrentDownloadingItem);
        Assert.Null(request.VerifiedPack);
        using var publication = new StoreItemFolders.LocalPackPublication(request);
        var result = LocalPackItemReader.Prepare(request, _ => null, Path.Combine(_directory, "items"), publication);
        Assert.True(result.Success);
        publication.Commit();
        Assert.Null(result.Result.Item3.target_executable_file);
        Assert.Null(result.Result.Item3.before_install_actions);
        Assert.False(Directory.Exists(source));
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "outside.txt"), "unowned");
        queue.CompleteCurrent(request);
        Assert.Equal("unowned", File.ReadAllText(Path.Combine(source, "outside.txt")));
        string abandoned = Directory.CreateDirectory(Path.Combine(_directory, "abandoned")).FullName;
        using (new LocalPackPreview(new LocalItemInitModel { StoreId = "ITEM01" }, abandoned, null)) { }
        Assert.False(Directory.Exists(abandoned));
    }

    [Fact]
    public void FailedPromotionRestoresThePreviousItem()
    {
        string item = Directory.CreateDirectory(Path.Combine(_directory, "installed")).FullName;
        File.WriteAllText(Path.Combine(item, "settings.txt"), "previous settings");

        Assert.ThrowsAny<IOException>(() =>
            StoreItemFolders.MoveItemFolderIntoPlace(item, Path.Combine(_directory, "absent")));

        Assert.Equal("previous settings", File.ReadAllText(Path.Combine(item, "settings.txt")));
        Assert.Equal(item, Assert.Single(Directory.EnumerateDirectories(_directory)));
    }

    [Fact]
    public void SignedSelectionCannotPublishAnotherItemsManifest()
    {
        string source = Directory.CreateDirectory(Path.Combine(_directory, "selection")).FullName;
        string items = Directory.CreateDirectory(Path.Combine(_directory, "Items")).FullName;
        string original = Directory.CreateDirectory(Path.Combine(items, "PREVIEW01")).FullName;
        File.WriteAllText(Path.Combine(original, "settings.txt"), "existing settings");
        File.WriteAllText(Path.Combine(source, "init.json"), """{"StoreId":"OTHER02","Name":"Different package"}""");
        using VerifiedArchiveSource files = VerifiedArchiveSource.Open(source);
        using VerifiedArchiveSnapshot snapshot = files.Seal(Path.Combine(_directory, "selection.snapshot"));
        var request = new QueueItemModel("PREVIEW01", "selected") { VerifiedPack = snapshot };

        using var publication = new StoreItemFolders.LocalPackPublication(request);
        var result = LocalPackItemReader.Prepare(request, _ => null, items, publication);

        Assert.False(result.Success);
        Assert.Equal("existing settings", File.ReadAllText(Path.Combine(original, "settings.txt")));
        Assert.Equal(original, Assert.Single(Directory.EnumerateDirectories(items)));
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
            """{"StoreId":"ITEM01","Name":"Verified settings","Version":"1.2.3","ExecutableFile":"bin/verified.exe","BeforeInstallActions":"before","AfterInstallActions":"after"}""");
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

            using var publication = new StoreItemFolders.LocalPackPublication(request);
            var result = LocalPackItemReader.Prepare(request, _ => null, itemsDirectory, publication);

            Assert.True(result.Success);
            publication.Commit();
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
        File.WriteAllText(Path.Combine(incoming, "init.json"), """{"StoreId":"ITEM01","Name":"Ordinary settings","Version":"1.0"}""");
        File.WriteAllText(Path.Combine(incoming, "settings.txt"), "ordinary text");

        using VerifiedArchiveSource source = VerifiedArchiveSource.Open(incoming);
        using VerifiedArchiveSnapshot snapshot = source.Seal(Path.Combine(_directory, "ordinary.snapshot"));
        string itemsDirectory = Path.Combine(_directory, "Items");
        string installed = Path.Combine(itemsDirectory, "ITEM01");
        Directory.CreateDirectory(installed);
        File.WriteAllText(Path.Combine(installed, "previous.txt"), "previous settings");
        var request = new QueueItemModel("ITEM01", "test") { VerifiedPack = snapshot };

        using var publication = new StoreItemFolders.LocalPackPublication(request);
        var result = LocalPackItemReader.Prepare(request, _ => null, itemsDirectory, publication);

        Assert.True(result.Success);
        publication.Commit();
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

        using var preview = new LocalPackPreview(new LocalItemInitModel { StoreId = "ITEM01" }, string.Empty, duplicate);
        Assert.False(preview.TryEnqueue(queue, CancellationToken.None));

        Assert.Equal(operation, queue.GetCurrentQueueOperationId());
        Assert.Equal(beforeDuplicate, notifications);
        Assert.Throws<ObjectDisposedException>(() => duplicate.ReadText("init.json"));
    }
}
