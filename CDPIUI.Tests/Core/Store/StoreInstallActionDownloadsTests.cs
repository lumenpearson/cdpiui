using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using CDPIUI.Core.Store;
using CDPIUI.Core.Store.Network;
using CDPIUI.Shared.Logger;

namespace CDPIUI.Tests.Core.Store;

public sealed class StoreInstallActionDownloadsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmittedDownloadsFinishBeforeThePhaseAppliesFiles(bool matchingDigest)
    {
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("cdpiui-action-downloads-");
        try
        {
            string itemFolder = scratch.CreateSubdirectory("item").FullName;
            string staging = scratch.CreateSubdirectory("staging").FullName;
            string annotation = Path.Combine(itemFolder, "custom-name.json");
            string extracted = Path.Combine(itemFolder, "example.txt");
            File.WriteAllText(annotation, "existing annotation");
            var observedAnnotations = new List<string>();
            byte[] raw = "{}"u8.ToArray();
            byte[] archive = CreateFixtureArchive();
            using var client = new HttpClient(new ActionAssetHandler(path =>
            {
                observedAnnotations.Add(File.ReadAllText(annotation));
                return path == "/source.json" ? raw : archive;
            }));
            using var worker = CreateWorker(client, staging);
            string archiveDigest = Convert.ToHexString(SHA256.HashData(matchingDigest ? archive : raw));
            string actions = "download=ignored$SEPARATORignored;DOWNLOAD=ignored$separatorignored;" +
                "DOWNLOAD=https://example.invalid/source.json$SEPARATORcustom-name;" +
                $"DOWNLOAD=https://example.invalid/source.ZIP$SEPARATORunused-name$SEPARATOR {archiveDigest} $SEPARATORignored";

            bool result = await OnlineItemsInstallationService.ApplyEmittedDownloadsAsync(actions, itemFolder, worker);

            Assert.Equal(matchingDigest, result);
            Assert.Equal(new[] { "existing annotation", "existing annotation" }, observedAnnotations);
            Assert.Equal(matchingDigest ? "{}" : "existing annotation", File.ReadAllText(annotation));
            if (matchingDigest)
                Assert.Equal("archive text", File.ReadAllText(extracted));
            else
                Assert.False(File.Exists(extracted));
            Assert.Empty(Directory.GetFileSystemEntries(staging));
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 2)]
    public async Task PhaseCountOrByteRefusalPreservesExistingFiles(int maxAssets, int expectedRequests)
    {
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("cdpiui-action-budget-");
        try
        {
            string itemFolder = scratch.CreateSubdirectory("item").FullName;
            string staging = scratch.CreateSubdirectory("staging").FullName;
            string existing = Path.Combine(itemFolder, "first.txt");
            File.WriteAllText(existing, "installed version");
            int requested = 0;
            int stagedAtSecondRequest = -1;
            using var client = new HttpClient(new ActionAssetHandler(path =>
            {
                requested++;
                if (path == "/second.txt")
                    stagedAtSecondRequest = Directory.GetFileSystemEntries(staging).Length;
                return "abc"u8.ToArray();
            }));
            using var worker = CreateWorker(client, staging);
            var limits = new DownloadWorker.AssetPreparationLimits(
                MaxAssets: maxAssets, MaxBytes: 5, Timeout: TimeSpan.FromSeconds(15),
                Transfer: new RequestWorker.ResponseBudget(3, TimeSpan.FromSeconds(10)));
            string actions = "DOWNLOAD=https://example.invalid/first.txt$SEPARATORfirst;" +
                "DOWNLOAD=https://example.invalid/second.txt$SEPARATORsecond;";
            if (maxAssets == 1)
                actions += "DOWNLOAD=not a URL$SEPARATORignored-after-count-refusal";

            Assert.False(await OnlineItemsInstallationService.ApplyEmittedDownloadsAsync(actions, itemFolder, worker, limits));

            Assert.Equal(expectedRequests, requested);
            if (expectedRequests == 2)
                Assert.Equal(1, stagedAtSecondRequest);
            Assert.Equal("installed version", File.ReadAllText(existing));
            Assert.False(File.Exists(Path.Combine(itemFolder, "second.txt")));
            Assert.Empty(Directory.GetFileSystemEntries(staging));
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmittedRawReplacementReleasesBothStagesAndKeepsAFileThatCannotBeReplaced(bool heldForReading)
    {
        if (heldForReading && !OperatingSystem.IsWindows())
            return;

        DirectoryInfo scratch = Directory.CreateTempSubdirectory("cdpiui-action-publication-");
        try
        {
            string itemFolder = scratch.CreateSubdirectory("item").FullName;
            string staging = scratch.CreateSubdirectory("staging").FullName;
            string settings = Path.Combine(itemFolder, "settings.txt");
            File.WriteAllText(settings, "previous settings");
            using var client = new HttpClient(new ActionAssetHandler(_ => "ordinary settings"u8.ToArray()));
            using var worker = CreateWorker(client, staging);

            using (heldForReading ? File.Open(settings, FileMode.Open, FileAccess.Read, FileShare.Read) : null)
            {
                bool result = await OnlineItemsInstallationService.ApplyEmittedDownloadsAsync(
                    "DOWNLOAD=https://example.invalid/input.txt$SEPARATORsettings", itemFolder, worker);
                Assert.Equal(!heldForReading, result);
            }

            Assert.Equal(heldForReading ? "previous settings" : "ordinary settings", File.ReadAllText(settings));
            Assert.Equal(settings, Assert.Single(Directory.EnumerateFiles(itemFolder)));
            Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CancelledPhaseReturnsBeforeValidatingAnEmittedRecord()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var client = new HttpClient(new ActionAssetHandler(_ => throw new InvalidOperationException("Unexpected request")));
        using var worker = CreateWorker(client, string.Empty, cancellation.Token);

        Assert.False(await OnlineItemsInstallationService.ApplyEmittedDownloadsAsync(
            "DOWNLOAD=not a URL$SEPARATORexample", string.Empty, worker));
        Assert.Null(worker.LastError);
    }

    private static DownloadWorker CreateWorker(HttpClient client, string staging, CancellationToken cancellationToken = default) =>
        new("action-fixture", cancellationToken, staging, new RequestWorker(client, useStoreProxy: false),
            new LoggerBase(actualPath: null, LogSelevirity.WARN));

    private static byte[] CreateFixtureArchive()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using Stream entry = zip.CreateEntry("example.txt").Open();
            entry.Write("archive text"u8);
        }

        return buffer.ToArray();
    }

    private sealed class ActionAssetHandler(Func<string, byte[]> asset) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(asset(request.RequestUri!.AbsolutePath)),
            });
    }
}
