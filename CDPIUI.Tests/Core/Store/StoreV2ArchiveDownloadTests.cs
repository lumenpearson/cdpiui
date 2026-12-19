using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using CDPIUI.Core.Store.Network;
using CDPIUI.Core.Store.Repository;
using CDPIUI.Shared.Logger;

namespace CDPIUI.Tests.Core.Store;

public sealed class StoreV2ArchiveDownloadTests : IDisposable
{
    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("cdpiui-v2-archive-tests-");
    private static readonly Uri Source = new("https://github.com/owner/tool/releases/download/v1/tool.zip");

    [Fact]
    public async Task VerifiedArchiveIsExtractedFromTheOnlyTransfer()
    {
        byte[] zip = CreateArchive();
        string stage = CreateStage();
        var handler = new ArchiveHandler(zip);
        using var client = new HttpClient(handler);
        using var worker = CreateWorker(client);

        Assert.True(await worker.DownloadVerifiedArchiveAsync(Pin(zip), stage, "bundle/"));

        Assert.Equal(1, handler.Requests);
        Assert.Equal("package data", File.ReadAllText(Path.Combine(stage, "content.txt")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(DownloadDirectory));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-1, false)]
    [InlineData(1, false)]
    public async Task RejectedArchiveLeavesTheDestinationEmpty(int sizeOffset, bool wrongDigest)
    {
        byte[] zip = CreateArchive();
        string stage = CreateStage();
        var handler = new ArchiveHandler(zip);
        using var client = new HttpClient(handler);
        using var worker = CreateWorker(client);
        var expected = Pin(zip) with { Size = zip.Length + sizeOffset };
        if (wrongDigest)
            expected = expected with { Sha256 = new string('0', 64) };

        Assert.False(await worker.DownloadVerifiedArchiveAsync(expected, stage));

        Assert.Equal(1, handler.Requests);
        Assert.Empty(Directory.EnumerateFileSystemEntries(stage));
        Assert.Empty(Directory.EnumerateFileSystemEntries(DownloadDirectory));
    }

    [Fact]
    public async Task ArchiveAboveTheSignedDownloadBudgetIsRejectedBeforeNetworkAccess()
    {
        byte[] zip = CreateArchive();
        string stage = CreateStage();
        var handler = new ArchiveHandler(zip);
        using var client = new HttpClient(handler);
        using var worker = CreateWorker(client);

        Assert.False(await worker.DownloadVerifiedArchiveAsync(Pin(zip) with { Size = 64 * 1024 * 1024 + 1 }, stage));

        Assert.Equal(0, handler.Requests);
        Assert.Empty(Directory.EnumerateFileSystemEntries(stage));
    }

    [Fact]
    public async Task ExistingDestinationContentsArePreserved()
    {
        byte[] zip = CreateArchive();
        string stage = CreateStage();
        string existing = Path.Combine(stage, "content.txt");
        File.WriteAllText(existing, "existing data");
        var handler = new ArchiveHandler(zip);
        using var client = new HttpClient(handler);
        using var worker = CreateWorker(client);

        Assert.False(await worker.DownloadVerifiedArchiveAsync(Pin(zip), stage));

        Assert.Equal(0, handler.Requests);
        Assert.Equal("existing data", File.ReadAllText(existing));
    }

    private string DownloadDirectory => Path.Combine(_scratch.FullName, "downloads");

    private string CreateStage() => _scratch.CreateSubdirectory("stage").FullName;

    private DownloadWorker CreateWorker(HttpClient client) => new("test", CancellationToken.None, DownloadDirectory,
        new RequestWorker(client, useStoreProxy: false), new LoggerBase(null, LogSelevirity.DEBG), verifiedArchiveClient: client);

    private static StoreV2AssetVerification.AssetPin Pin(byte[] archive) =>
        new("TEST01", "primary", Source, archive.Length, Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant());

    private static byte[] CreateArchive()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("bundle/content.txt").Open());
            writer.Write("package data");
        }

        return buffer.ToArray();
    }

    private sealed class ArchiveHandler(byte[] archive) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Assert.Equal(Source, request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new NonSeekableStream(archive)),
            });
        }
    }

    private sealed class NonSeekableStream(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;
    }

    public void Dispose() => _scratch.Delete(recursive: true);
}
