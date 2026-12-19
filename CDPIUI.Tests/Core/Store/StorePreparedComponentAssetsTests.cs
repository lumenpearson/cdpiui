using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using CDPIUI.Core.Store;
using CDPIUI.Core.Store.Network;
using CDPIUI.Core.Store.Network.Models;
using CDPIUI.Core.Store.ViewModels;
using CDPIUI.Shared;
using CDPIUI.Shared.Logger;
using CDPIUI.Shared.Models;

namespace CDPIUI.Tests.Core.Store;

public sealed class StorePreparedComponentAssetsTests
{
    [Fact]
    public void InstalledOnlineComponentsAndAddonsSelectPrimaryAssetPreparation()
    {
        Assert.True(StoreHelper.ShouldPrepareInstalledPrimaryAssets("ASPEWK002", "addon", isLocalPack: false));
        Assert.True(StoreHelper.ShouldPrepareInstalledPrimaryAssets("EXAMPLE001", "component", isLocalPack: false));

        Assert.False(StoreHelper.ShouldPrepareInstalledPrimaryAssets("ASPEWK002", "Addon", isLocalPack: false));
        Assert.False(StoreHelper.ShouldPrepareInstalledPrimaryAssets("ASPEWK002", "addon", isLocalPack: true));
        Assert.False(StoreHelper.ShouldPrepareInstalledPrimaryAssets("ASPEWK002", null, isLocalPack: false));
        Assert.False(StoreHelper.ShouldPrepareInstalledPrimaryAssets("EXAMPLE001", "configlist", isLocalPack: false));
        Assert.False(StoreHelper.ShouldPrepareInstalledPrimaryAssets(SharedConstants.ApplicationStoreId, "component", isLocalPack: false));
        Assert.False(StoreHelper.ShouldPrepareInstalledPrimaryAssets(SharedConstants.LocalUserItemsId, "addon", isLocalPack: false));
    }

    [Theory]
    [InlineData("abcd", true)]
    [InlineData("abce", false)]
    [InlineData(null, false)]
    public async Task PrimaryDownloadsAndDigestsFinishBeforeStopAndApply(string? secondAsset, bool preparationSucceeds)
    {
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("cdpiui-prepared-assets-tests-");
        try
        {
            string staging = scratch.CreateSubdirectory("staging").FullName;
            string installed = scratch.CreateSubdirectory("installed").FullName;
            string firstFile = Path.Combine(installed, "first.data");
            string secondFile = Path.Combine(installed, "second.txt");
            File.WriteAllText(firstFile, "installed first");
            File.WriteAllText(secondFile, "installed second");
            var trace = new List<string>();
            byte[] archive = CreateFixtureArchive();
            using var client = new HttpClient(new AssetHandler(archive, secondAsset, trace));
            var request = new RequestWorker(client, useStoreProxy: false);
            var logger = new LoggerBase(actualPath: null, LogSelevirity.WARN);
            using var worker = new DownloadWorker("prepared-assets", CancellationToken.None, staging, request, logger,
                new RequestWorker.ResponseBudget(512, TimeSpan.FromSeconds(30)));

            worker.StageChanged += change =>
            {
                if (change.Item2 == "Completed")
                    trace.Add("apply:" + File.ReadAllText(firstFile) + "/" + File.ReadAllText(secondFile));
            };

            OperationResultModel<EmptyResult> result = await worker.PrepareAndApplyComponentAssetsAsync(
                [
                    Asset("first", Convert.ToHexString(SHA256.HashData(archive)), "archive"),
                    Asset("second", "88d4266fd4e6338d13b845fcf289579d209c897823b9217da3e161936f031589"),
                ],
                installed,
                () =>
                {
                    Assert.Equal("installed first", File.ReadAllText(firstFile));
                    Assert.Equal("installed second", File.ReadAllText(secondFile));
                    Assert.Equal(2, Directory.GetFileSystemEntries(staging).Length);
                    trace.Add("stop");
                    return Task.FromResult(OperationResultModel<EmptyResult>.SuccessResult());
                });

            Assert.Equal(preparationSucceeds, result.Success);
            Assert.Empty(Directory.GetFileSystemEntries(staging));
            if (preparationSucceeds)
            {
                Assert.Equal(new[]
                {
                    "download:first", "download:second", "stop",
                    "apply:abc/installed second", "apply:abc/abcd",
                }, trace);
            }
            else
            {
                Assert.Equal(new[] { "download:first", "download:second" }, trace);
                Assert.Equal("installed first", File.ReadAllText(firstFile));
                Assert.Equal("installed second", File.ReadAllText(secondFile));
            }
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedPreparedCopyPreservesTheInstalledFile(bool cancel)
    {
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("cdpiui-prepared-copy-tests-");
        try
        {
            string destination = Path.Combine(scratch.FullName, "component.txt");
            File.WriteAllText(destination, "old version");
            using var cancellation = new CancellationTokenSource();
            using var prepared = new InterruptedCopy(cancellation, cancel);
            var copiedFiles = new List<string>();

            Task copy = DownloadWorker.CopyPreparedFileAsync(prepared, destination, copiedFiles, cancellation.Token);
            if (cancel)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copy);
            else
                await Assert.ThrowsAsync<IOException>(() => copy);

            Assert.Equal("old version", File.ReadAllText(destination));
            Assert.Empty(copiedFiles);
            Assert.Equal(destination, Assert.Single(Directory.EnumerateFiles(scratch.FullName)));
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    public async Task PreparedApplyReportsWhatCommittedWhenCancellationArrives(
        bool cancelBeforeCommit, bool hasAnotherAsset, bool success)
    {
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("cdpiui-prepared-boundary-tests-");
        try
        {
            string staging = scratch.CreateSubdirectory("staging").FullName;
            string installed = scratch.CreateSubdirectory("installed").FullName;
            string destination = Path.Combine(installed, "second.txt");
            string otherDestination = Path.Combine(installed, "last.txt");
            File.WriteAllText(destination, "old version");
            File.WriteAllText(otherDestination, "other version");
            using var cancellation = new CancellationTokenSource();
            using var client = new HttpClient(new AssetHandler([], "abcd", []));
            var request = new RequestWorker(client, useStoreProxy: false);
            var logger = new LoggerBase(actualPath: null, LogSelevirity.WARN);
            using var worker = new DownloadWorker("prepared-boundary", cancellation.Token, staging, request, logger,
                new RequestWorker.ResponseBudget(16, TimeSpan.FromSeconds(30)));
            worker.StageChanged += change =>
            {
                if (!cancelBeforeCommit && change.Item2 == "Completed")
                    cancellation.Cancel();
            };

            string digest = Convert.ToHexString(SHA256.HashData("abcd"u8));
            var assets = new List<DownloadLinkModel> { Asset("second", digest) };
            if (hasAnotherAsset)
                assets.Add(Asset("last", digest));

            OperationResultModel<EmptyResult> result = await worker.PrepareAndApplyComponentAssetsAsync(
                assets, installed, () =>
                {
                    if (cancelBeforeCommit)
                        cancellation.Cancel();
                    return Task.FromResult(OperationResultModel<EmptyResult>.SuccessResult());
                });

            Assert.Equal(success, result.Success);
            var expected = cancelBeforeCommit ? PreparedAssetPublication.Unchanged
                : hasAnotherAsset ? PreparedAssetPublication.FilesMayHaveChanged : PreparedAssetPublication.SingleFileCommitted;
            Assert.Equal(expected, worker.PreparedPublication);
            Assert.Equal(cancelBeforeCommit ? "old version" : "abcd", File.ReadAllText(destination));
            Assert.Equal("other version", File.ReadAllText(otherDestination));
            Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, null, null, true)]
    [InlineData(true, null, null, false)]
    [InlineData(false, "before", null, false)]
    [InlineData(false, null, "after", false)]
    public void OnlyAnActionlessRetainedFileCanFinishRegistrationAfterCancellation(
        bool cleanDirectory, string? beforeAction, string? afterAction, bool finish)
    {
        var item = new RepoItemModel { before_install_actions = beforeAction, after_install_actions = afterAction };

        Assert.Equal(finish, StoreHelper.CanFinishCommittedFileUpdate(
            PreparedAssetPublication.SingleFileCommitted, cleanDirectory, item));
        Assert.False(StoreHelper.CanFinishCommittedFileUpdate(PreparedAssetPublication.FilesMayHaveChanged, false, item));
    }

    private sealed class InterruptedCopy(CancellationTokenSource cancellation, bool cancel) : MemoryStream
    {
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await destination.WriteAsync("new "u8.ToArray(), cancellationToken);
            if (!cancel)
                throw new IOException("Fixture output failure.");
            cancellation.Cancel();
        }
    }

    private static DownloadLinkModel Asset(string name, string digest, string type = "raw") => new()
    {
        link = $"https://example.invalid/{name}",
        target_executable_file = name,
        type = type,
        sha256 = digest,
    };

    private static byte[] CreateFixtureArchive()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using Stream entry = zip.CreateEntry("first.data").Open();
            entry.Write("abc"u8);
        }

        return buffer.ToArray();
    }

    private sealed class AssetHandler(byte[] archive, string? secondAsset, List<string> trace) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string name = request.RequestUri!.AbsolutePath.TrimStart('/');
            trace.Add($"download:{name}");
            HttpContent content = name == "first"
                ? new ByteArrayContent(archive)
                : new ByteArrayContent(secondAsset == null ? new byte[513] : Encoding.UTF8.GetBytes(secondAsset));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
