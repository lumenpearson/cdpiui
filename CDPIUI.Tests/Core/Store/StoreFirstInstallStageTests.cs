using CDPIUI.Core.Store;
using CDPIUI.Core.Store.Network.Models;
using CDPIUI.Core.Store.ViewModels;
using CDPIUI.Shared.Security;

namespace CDPIUI.Tests.Core.Store;

public sealed class StoreFirstInstallStageTests : IDisposable
{
    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("cdpiui-first-install-");
    private readonly DirectoryInfo _items;
    private string ItemFolder => Path.Combine(_items.FullName, "TESTAA001");

    public StoreFirstInstallStageTests() =>
        _items = _scratch.CreateSubdirectory(Path.Combine("Store", "Items"));

    [Fact]
    public void CancellationAfterAcquisitionLeavesNoPublishedItem()
    {
        using var cancellation = new CancellationTokenSource();
        using (var stage = new StoreFirstInstallStage(ItemFolder))
        {
            string downloadDirectory = stage.CreateStagingDirectory();
            File.WriteAllText(Path.Combine(downloadDirectory, "list.txt"), "ordinary fixture");
            cancellation.Cancel();

            Assert.False(stage.PublishUnlessCancelled(cancellation.Token));
            Assert.False(stage.CanUseExistingFailureCleanup);
            Assert.False(Directory.Exists(ItemFolder));
        }
        Assert.Empty(_items.EnumerateFileSystemInfos());
        Assert.Empty(_items.Parent!.EnumerateDirectories(".install-*"));
    }

    [Fact]
    public void SuccessfulPublicationKeepsTheFilesAtTheCanonicalPath()
    {
        using (var stage = new StoreFirstInstallStage(ItemFolder))
        {
            string downloadDirectory = stage.CreateStagingDirectory();
            string lists = Path.Combine(downloadDirectory, "lists");
            Directory.CreateDirectory(lists);
            string stagedFile = Path.Combine(lists, "list.txt");
            File.WriteAllText(stagedFile, "ordinary fixture");
            Assert.Null(ExecutableApprovals.GetStoreItemDirectory(stagedFile));

            Assert.True(stage.PublishUnlessCancelled(CancellationToken.None));
            Assert.True(stage.IsPublished);
            Assert.True(stage.CanUseExistingFailureCleanup);
            Assert.False(Directory.Exists(downloadDirectory));
        }
        string publishedFile = Path.Combine(ItemFolder, "lists", "list.txt");
        Assert.Equal("ordinary fixture", File.ReadAllText(publishedFile));
        Assert.Equal(ItemFolder, ExecutableApprovals.GetStoreItemDirectory(publishedFile));
    }

    [Fact]
    public void PublicationCollisionPreservesTheOtherFolderAndCleansOnlyStaging()
    {
        string marker = Path.Combine(ItemFolder, "original.txt");
        using (var stage = new StoreFirstInstallStage(ItemFolder))
        {
            string downloadDirectory = stage.CreateStagingDirectory();
            File.WriteAllText(Path.Combine(downloadDirectory, "list.txt"), "new file");
            Directory.CreateDirectory(ItemFolder);
            File.WriteAllText(marker, "another operation");

            Assert.Throws<IOException>(() => stage.PublishUnlessCancelled(CancellationToken.None));
            Assert.False(stage.IsPublished);
            Assert.False(stage.CanUseExistingFailureCleanup);
        }
        Assert.Equal("another operation", File.ReadAllText(marker));
        Assert.Equal(ItemFolder, Assert.Single(_items.EnumerateDirectories()).FullName);
        Assert.Empty(_items.Parent!.EnumerateDirectories(".install-*"));
    }

    [Fact]
    public void CanonicalTransferReservesAnEmptyItemFolderWithoutCommitting()
    {
        using var stage = new StoreFirstInstallStage(ItemFolder);

        Assert.Equal(ItemFolder, stage.CreateCanonicalFolder());
        Assert.True(Directory.Exists(ItemFolder));
        Assert.False(stage.IsPublished);
        Assert.True(stage.CanUseExistingFailureCleanup);
    }

    [Fact]
    public void CanonicalTransferCollisionOnlyRemovesItsStagingDirectory()
    {
        Directory.CreateDirectory(ItemFolder);
        string marker = Path.Combine(ItemFolder, "keep.txt");
        File.WriteAllText(marker, "existing content");

        using (var stage = new StoreFirstInstallStage(ItemFolder))
        {
            Assert.Throws<IOException>(() => stage.CreateCanonicalFolder());
            Assert.False(stage.CanUseExistingFailureCleanup);
        }

        Assert.Equal("existing content", File.ReadAllText(marker));
        Assert.Equal(ItemFolder, Assert.Single(_items.EnumerateDirectories()).FullName);
        Assert.Empty(_items.Parent!.EnumerateDirectories(".install-*"));
    }

    [Theory]
    [InlineData("raw", "lst", null, null, true)]
    [InlineData("archive", "signedZip", null, null, true)]
    [InlineData("raw", "msi", null, null, false)]
    [InlineData("elmsi", "raw", null, null, false)]
    [InlineData("raw", "raw", "configured before action", null, false)]
    [InlineData("raw", "raw", null, "configured after action", false)]
    public void OnlyFileAcquisitionWithoutInstallActionsCanUseStaging(
        string itemFileType, string linkFileType, string? before, string? after, bool expected)
    {
        RepoItemModel item = new()
        {
            filetype = itemFileType,
            before_install_actions = before,
            after_install_actions = after
        };
        Assert.Equal(expected, OnlineItemsInstallationService.CanStageDownloads(
            item, [new APILinkModel(), new DownloadLinkModel { type = linkFileType }]));
    }

    public void Dispose() => _scratch.Delete(recursive: true);
}
