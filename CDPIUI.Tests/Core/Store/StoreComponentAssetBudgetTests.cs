using System.Net;
using System.Text;
using CDPIUI.Core.Store;
using CDPIUI.Core.Store.Network;
using CDPIUI.Core.Store.Queue;
using CDPIUI.Shared;
using CDPIUI.Shared.Basic.Filesystem;
using CDPIUI.Shared.Logger;

namespace CDPIUI.Tests.Core.Store;

public sealed class StoreComponentAssetBudgetTests
{
    private const string SourceUrl = "https://example.invalid/component.txt";
    private const string ThreeByteDigest = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
    private const string FourByteDigest = "88d4266fd4e6338d13b845fcf289579d209c897823b9217da3e161936f031589";
    private static readonly RequestWorker.ResponseBudget Budget = new(4, TimeSpan.FromSeconds(30));

    [Theory]
    [InlineData("abc", ThreeByteDigest, true)]
    [InlineData("abcd", FourByteDigest, true)]
    [InlineData("abc", ThreeByteDigest, false)]
    [InlineData("abcd", FourByteDigest, false)]
    public async Task OrdinaryAssetWithinBudgetPreservesProgressAndDigest(
        string content, string digest, bool declaresLength)
    {
        using var fixture = new AssetFixture(content, declaresLength ? content.Length : null, Budget);

        Assert.True(await fixture.DownloadAsync(digest));

        Assert.Equal(content, File.ReadAllText(fixture.InstalledFile));
        Assert.Empty(Directory.GetFileSystemEntries(fixture.StagingDirectory));
        Assert.Equal(new[] { "Downloading", "Completed" }, fixture.Stages);
        if (declaresLength)
            Assert.Equal(100d, fixture.Progress.Last());
        else
            Assert.Empty(fixture.Progress);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfiguredProxyPreservesTheAssetLimit(bool withinBudget)
    {
        string body = withinBudget ? "abcd" : "abcde";
        using var fixture = new AssetFixture(body, withinBudget ? body.Length : null, Budget, viaProxy: true);

        Assert.Equal(withinBudget, await fixture.DownloadAsync(withinBudget ? FourByteDigest : null));

        Uri requestUri = Assert.IsType<Uri>(fixture.Handler.RequestUri);
        Assert.Equal("https", requestUri.Scheme);
        Assert.Equal("proxy.example.invalid", requestUri.Host);
        Assert.Equal("/v1/fetch", requestUri.AbsolutePath);
        Assert.StartsWith("?u=", requestUri.Query);
        string encodedSource = Uri.UnescapeDataString(requestUri.Query[3..]);
        string paddedSource = encodedSource.PadRight((encodedSource.Length + 3) / 4 * 4, '=');
        Assert.Equal(SourceUrl, Encoding.UTF8.GetString(Convert.FromBase64String(paddedSource)));
        Assert.Equal("fixture-proxy-key", fixture.Handler.ProxyKey);
        Assert.False(fixture.Handler.HasAuthorization);
        Assert.Equal(withinBudget ? "abcd" : "installed version", File.ReadAllText(fixture.InstalledFile));
        Assert.Empty(Directory.GetFileSystemEntries(fixture.StagingDirectory));
        if (withinBudget)
            Assert.Equal(100d, fixture.Progress.Last());
        else
            Assert.Empty(fixture.Progress);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QueueOperationSelectsTheComponentProfile(bool applicationUpdate)
    {
        string itemId = applicationUpdate ? SharedConstants.ApplicationStoreId : "fixture-component";
        var item = new QueueItemModel(itemId, "fixture-operation");

        RequestWorker.ResponseBudget? budget = OnlineItemsInstallationService.GetComponentAssetBudget(item);

        Assert.Equal(!applicationUpdate, budget.HasValue);
    }

    [Theory]
    [InlineData(5, 0)]
    [InlineData(null, 5)]
    public async Task SizeRefusalKeepsInstalledFileAndRemovesOwnedStage(int? declaredLength, int bytesRead)
    {
        using var fixture = new AssetFixture("abcde", declaredLength, Budget);

        Assert.False(await fixture.DownloadAsync());

        Assert.Equal(bytesRead, fixture.Body.BytesRead);
        Assert.Equal(new[] { "Downloading", "ErrorHappens" }, fixture.Stages);
        Assert.Equal("installed version", File.ReadAllText(fixture.InstalledFile));
        Assert.Empty(Directory.GetFileSystemEntries(fixture.StagingDirectory));
    }

    [Fact]
    public async Task BodyOverflowStopsBeforeStagingTheExtraByte()
    {
        using var fixture = new AssetFixture("abcdef", declaredLength: null, Budget);
        string temporaryFile = Path.Combine(fixture.StagingDirectory, "owned-transfer.tmp");
        using var stage = new MemoryStream();

        HttpRequestException error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            fixture.Request.DownloadComponentAssetAsync(
                SourceUrl, temporaryFile, Budget, () => stage, progress: null, CancellationToken.None));

        Assert.Equal(HttpRequestError.ConfigurationLimitExceeded, error.HttpRequestError);
        Assert.Equal(5, fixture.Body.BytesRead);
        Assert.Equal("abcd", Encoding.UTF8.GetString(stage.ToArray()));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task InterruptedTransferKeepsInstalledFileAndRemovesOwnedStage(bool callerCancels, bool viaProxy)
    {
        using var cancellation = new CancellationTokenSource();
        var bodyWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var budget = callerCancels ? Budget : new RequestWorker.ResponseBudget(4, TimeSpan.FromSeconds(1));
        using var fixture = new AssetFixture("ab", declaredLength: null, budget, cancellation.Token, bodyWaiting, viaProxy);

        Task<bool> transfer = fixture.DownloadAsync();
        try
        {
            await bodyWaiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, fixture.Body.BytesRead);
            Assert.Single(Directory.GetFiles(fixture.StagingDirectory, "store-asset-*.tmp"));
            Assert.Equal("installed version", File.ReadAllText(fixture.InstalledFile));
            Assert.False(transfer.IsCompleted);
            Assert.Equal(HttpMethod.Get, fixture.Handler.Method);
            Assert.False(fixture.Handler.HasAuthorization);
            Uri uri = Assert.IsType<Uri>(fixture.Handler.RequestUri);
            if (viaProxy)
            {
                Assert.Equal("https://proxy.example.invalid/v1/fetch", uri.GetLeftPart(UriPartial.Path));
                Assert.StartsWith("?u=", uri.Query);
                string encoded = Uri.UnescapeDataString(uri.Query[3..]);
                string padded = encoded.PadRight((encoded.Length + 3) / 4 * 4, '=');
                Assert.Equal(SourceUrl, Encoding.UTF8.GetString(Convert.FromBase64String(padded)));
                Assert.Equal("fixture-proxy-key", fixture.Handler.ProxyKey);
            }
            else
            {
                Assert.Equal(SourceUrl, uri.AbsoluteUri);
                Assert.Null(fixture.Handler.ProxyKey);
            }
            if (callerCancels)
                cancellation.Cancel();

            Assert.False(await transfer.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(callerCancels, cancellation.IsCancellationRequested);
            Assert.Equal(2, fixture.Body.BytesRead);
            Assert.Empty(fixture.Progress);
            if (callerCancels)
            {
                Assert.Null(fixture.Worker.LastError);
                Assert.Equal(new[] { "Downloading" }, fixture.Stages);
            }
            else
            {
                Assert.Equal("ERR_NET_DOWNLOAD_TIMEOUT", fixture.Worker.LastError?.ErrorCode);
                Assert.Equal(new[] { "Downloading", "ErrorHappens" }, fixture.Stages);
            }

            Assert.Equal("installed version", File.ReadAllText(fixture.InstalledFile));
            Assert.Empty(Directory.GetFileSystemEntries(fixture.StagingDirectory));
        }
        finally
        {
            // Release the inert fixture even if a test assertion fails before cancellation.
            cancellation.Cancel();
            await transfer.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task DigestMismatchStillKeepsInstalledFileAndRemovesOwnedStage()
    {
        using var fixture = new AssetFixture("abcd", declaredLength: 4, Budget);

        Assert.False(await fixture.DownloadAsync(ThreeByteDigest));

        Assert.Equal("ERR_DOWNLOAD_HASH_MISMATCH", fixture.Worker.LastError?.ErrorCode);
        Assert.Equal("installed version", File.ReadAllText(fixture.InstalledFile));
        Assert.Empty(Directory.GetFileSystemEntries(fixture.StagingDirectory));
    }

    [Fact]
    public async Task DownloadWithoutComponentProfileKeepsExistingTransferBehavior()
    {
        using var fixture = new AssetFixture("abcd", declaredLength: 4, budget: null);

        Assert.True(await fixture.DownloadAsync(FourByteDigest));

        Assert.Equal("abcd", File.ReadAllText(fixture.InstalledFile));
        Assert.Equal(100d, fixture.Progress.Last());
        Assert.Empty(Directory.GetFileSystemEntries(fixture.StagingDirectory));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public async Task FallbackTransferChecksBudgetBeforeOpeningStage(int length)
    {
        string payload = new('a', length);
        using var fixture = new AssetFixture(payload, length, budget: null);
        using var stage = new MemoryStream();
        string path = Path.Combine(fixture.StagingDirectory, "fallback-asset.tmp");
        bool opened = false;
        Task Transfer() => fixture.Request.DownloadFileAsync(SourceUrl, path, () =>
        {
            opened = true;
            return stage;
        }, progress: null, CancellationToken.None, Budget);

        if (length <= Budget.MaxBytes)
        {
            await Transfer();
            Assert.True(opened);
            Assert.Equal(payload, Encoding.UTF8.GetString(stage.ToArray()));
        }
        else
        {
            HttpRequestException error = await Assert.ThrowsAsync<HttpRequestException>(Transfer);
            Assert.Equal(HttpRequestError.ConfigurationLimitExceeded, error.HttpRequestError);
            Assert.False(opened);
            Assert.Equal(0, fixture.Body.BytesRead);
        }
    }

    private sealed class AssetFixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("cdpiui-asset-budget-tests-");
        private readonly HttpClient _client;
        private readonly string _installDirectory;

        internal AssetFixture(string text, int? declaredLength, RequestWorker.ResponseBudget? budget,
            CancellationToken cancellationToken = default, TaskCompletionSource? bodyWaiting = null,
            bool viaProxy = false)
        {
            _installDirectory = _root.CreateSubdirectory("installed").FullName;
            StagingDirectory = _root.CreateSubdirectory("staging").FullName;
            InstalledFile = Path.Combine(_installDirectory, "component.txt");
            File.WriteAllText(InstalledFile, "installed version");

            Body = new AssetBody(Encoding.UTF8.GetBytes(text), bodyWaiting);
            var content = new StreamContent(Body);
            content.Headers.ContentLength = declaredLength;
            Handler = new AssetHandler(content);
            _client = new HttpClient(Handler);
            Request = viaProxy
                ? new RequestWorker(_client, proxyUrl: "https://proxy.example.invalid", proxyKey: "fixture-proxy-key")
                : new RequestWorker(_client, useStoreProxy: false);
            var logger = new LoggerBase(actualPath: null, LogSelevirity.WARN);
            Worker = new DownloadWorker("component-asset", cancellationToken, StagingDirectory, Request, logger, budget);
            Worker.StageChanged += change => Stages.Add(change.Item2);
            Worker.ProgressChanged += change => Progress.Add(change.Item2);
        }

        internal AssetBody Body { get; }
        internal AssetHandler Handler { get; }
        internal RequestWorker Request { get; }
        internal DownloadWorker Worker { get; }
        internal string InstalledFile { get; }
        internal string StagingDirectory { get; }
        internal List<string> Stages { get; } = [];
        internal List<double> Progress { get; } = [];

        internal Task<bool> DownloadAsync(string? digest = null) =>
            Worker.DownloadAndExtractAsync(SourceUrl, _installDirectory,
                executableFileName: "component", filetype: FileExtensionTypes.raw, expectedSha256: digest);

        public void Dispose()
        {
            Worker.Dispose();
            _client.Dispose();
            _root.Delete(recursive: true);
        }
    }

    private sealed class AssetHandler(HttpContent content) : HttpMessageHandler
    {
        internal HttpMethod? Method { get; private set; }
        internal Uri? RequestUri { get; private set; }
        internal string? ProxyKey { get; private set; }
        internal bool HasAuthorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            RequestUri = request.RequestUri;
            ProxyKey = request.Headers.TryGetValues("X-Key", out var keys) ? keys.Single() : null;
            HasAuthorization = request.Headers.Authorization is not null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class AssetBody(byte[] content, TaskCompletionSource? bodyWaiting) : MemoryStream(content)
    {
        public override bool CanSeek => false;
        internal int BytesRead { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await base.ReadAsync(buffer[..Math.Min(2, buffer.Length)], cancellationToken);
            BytesRead += read;
            if (read == 0 && bodyWaiting is not null)
            {
                bodyWaiting.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return read;
        }
    }
}
