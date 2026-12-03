using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using CDPIUI.Core.Store.Network;
using CDPIUI.Core.Store.Repository;

namespace CDPIUI.Tests.Core.Store;

public class StoreResponseBudgetTests
{
    private const string SourceUrl = "https://api.github.com/repos/example/store/releases/latest";
    private static readonly RequestWorker.ResponseBudget Budget = new(4, TimeSpan.FromSeconds(30));

    [Fact]
    public async Task StoreApiUsesItsOwnResponseBufferBudget()
    {
        using var client = CreateClient(new StringContent("{}"));
        client.MaxResponseContentBufferSize = 1;
        using var worker = new RequestWorker(client, useStoreProxy: false);

        string json = await worker.GetReleaseJsonAsync(SourceUrl, budget: Budget);

        Assert.Equal("{}", json);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public async Task ArchiveAcceptsBodiesWithinTheBudgetWithoutALengthHeader(int length)
    {
        byte[] bytes = Enumerable.Range(1, length).Select(value => (byte)value).ToArray();
        using var source = new ChunkedResponseStream(bytes);
        using var client = CreateClient(new StreamContent(source));
        using var worker = new RequestWorker(client, useStoreProxy: false);
        using var destination = new MemoryStream();

        await DownloadArchiveAsync(worker, () => destination);

        Assert.Equal(bytes, destination.ToArray());
        Assert.True(Assert.Single(source.ReadTokens).CanBeCanceled);
    }

    [Fact]
    public async Task ArchiveRejectsADeclaredLengthAboveTheBudgetBeforeOpeningStaging()
    {
        using var source = new ChunkedResponseStream([1, 2]);
        using var content = new StreamContent(source);
        content.Headers.ContentLength = 5;
        using var client = CreateClient(content);
        using var worker = new RequestWorker(client, useStoreProxy: false);
        bool opened = false;

        await AssertResponseTooLargeAsync(DownloadArchiveAsync(worker, () =>
        {
            opened = true;
            return Stream.Null;
        }));

        Assert.False(opened);
        Assert.Equal(0, source.BytesRead);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(3)]
    public async Task ArchiveNeverWritesBytesAboveTheBudget(int? declaredLength)
    {
        using var source = new ChunkedResponseStream([1, 2, 3, 4, 5, 6]);
        using var content = new StreamContent(source);
        content.Headers.ContentLength = declaredLength;
        using var client = CreateClient(content);
        using var worker = new RequestWorker(client, useStoreProxy: false);
        using var destination = new MemoryStream();

        await AssertResponseTooLargeAsync(DownloadArchiveAsync(worker, () => destination));

        Assert.Equal(new byte[] { 1, 2, 3, 4 }, destination.ToArray());
        Assert.Equal(5, source.BytesRead);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public async Task StoreItemAcceptsBodiesWithinTheBudgetWithoutALengthHeader(int length)
    {
        using var scratch = new ArchiveScratchDirectory();
        string destination = Path.Combine(scratch.Path, "item.tmp");
        byte[] bytes = Enumerable.Range(1, length).Select(value => (byte)value).ToArray();
        using var source = new ChunkedResponseStream(bytes);
        using var client = CreateClient(new StreamContent(source));
        using var worker = new RequestWorker(client, useStoreProxy: false);

        await worker.DownloadFileAsync(SourceUrl, destination, budget: Budget);

        Assert.Equal(bytes, await File.ReadAllBytesAsync(destination));
        Assert.True(Assert.Single(source.ReadTokens).CanBeCanceled);
    }

    [Fact]
    public async Task StoreItemRejectsADeclaredLengthAboveTheBudgetBeforeOpeningStaging()
    {
        using var scratch = new ArchiveScratchDirectory();
        string destination = Path.Combine(scratch.Path, "item.tmp");
        using var source = new ChunkedResponseStream([1, 2]);
        using var content = new StreamContent(source);
        content.Headers.ContentLength = 5;
        using var client = CreateClient(content);
        using var worker = new RequestWorker(client, useStoreProxy: false);

        await AssertResponseTooLargeAsync(worker.DownloadFileAsync(SourceUrl, destination, budget: Budget));

        Assert.False(File.Exists(destination));
        Assert.Equal(0, source.BytesRead);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(3)]
    public async Task StoreItemNeverKeepsBytesAboveTheBudget(int? declaredLength)
    {
        using var scratch = new ArchiveScratchDirectory();
        string destination = Path.Combine(scratch.Path, "item.tmp");
        using var source = new ChunkedResponseStream([1, 2, 3, 4, 5, 6]);
        using var content = new StreamContent(source);
        content.Headers.ContentLength = declaredLength;
        using var client = CreateClient(content);
        using var worker = new RequestWorker(client, useStoreProxy: false);

        await AssertResponseTooLargeAsync(worker.DownloadFileAsync(SourceUrl, destination, budget: Budget));

        Assert.False(File.Exists(destination));
        Assert.Equal(5, source.BytesRead);
    }

    [Fact]
    public async Task StoreItemDeadlineRemovesThePartialFile()
    {
        using var scratch = new ArchiveScratchDirectory();
        string destination = Path.Combine(scratch.Path, "item.tmp");
        var waitingForBody = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = CreateClient(new StreamContent(new ChunkedResponseStream([1, 2], waitingForBody)));
        using var worker = new RequestWorker(client, useStoreProxy: false);
        var budget = new RequestWorker.ResponseBudget(4, TimeSpan.FromSeconds(1));

        await Assert.ThrowsAsync<TimeoutException>(
            () => worker.DownloadFileAsync(SourceUrl, destination, budget: budget));

        Assert.True(waitingForBody.Task.IsCompletedSuccessfully);
        Assert.False(File.Exists(destination));
    }

    [Theory]
    [InlineData(" {}")]
    [InlineData("  {}")]
    public async Task ReleaseJsonAcceptsBodiesWithinTheBudgetWithoutALengthHeader(string json)
    {
        using var source = new ChunkedResponseStream(Encoding.UTF8.GetBytes(json));
        using var client = CreateClient(new StreamContent(source));
        using var worker = new RequestWorker(client, useStoreProxy: false);

        Assert.Equal(json, await worker.GetReleaseJsonAsync(SourceUrl, budget: Budget));
        Assert.True(Assert.Single(source.ReadTokens).CanBeCanceled);
    }

    [Fact]
    public async Task ReleaseJsonRejectsADeclaredLengthAboveTheBudgetBeforeReading()
    {
        using var source = new ChunkedResponseStream("{}"u8.ToArray());
        using var content = new StreamContent(source);
        content.Headers.ContentLength = 5;
        using var client = CreateClient(content);
        using var worker = new RequestWorker(client, useStoreProxy: false);

        await AssertResponseTooLargeAsync(worker.GetReleaseJsonAsync(SourceUrl, budget: Budget));

        Assert.Equal(0, source.BytesRead);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(3)]
    public async Task ReleaseJsonRejectsOverflowBeforeDecoding(int? declaredLength)
    {
        using var source = new ChunkedResponseStream("    {}"u8.ToArray());
        using var content = new StreamContent(source);
        content.Headers.ContentLength = declaredLength;
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "fixture-invalid-charset" };
        using var client = CreateClient(content);
        using var worker = new RequestWorker(client, useStoreProxy: false);

        await AssertResponseTooLargeAsync(worker.GetReleaseJsonAsync(SourceUrl, budget: Budget));

        Assert.Equal(5, source.BytesRead);
    }

    [Fact]
    public async Task ReleaseJsonPreservesTheDeclaredCharacterEncoding()
    {
        const string json = "{\"text\":\"é\"}";
        using var client = CreateClient(new StringContent(json, Encoding.Unicode, "application/json"));
        using var worker = new RequestWorker(client, useStoreProxy: false);

        Assert.Equal(json, await worker.GetReleaseJsonAsync(SourceUrl, budget: new(64, Budget.Timeout)));
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    [InlineData("utf-16BE")]
    [InlineData("utf-32")]
    public async Task ReleaseJsonWithAByteOrderMarkDecodesWithoutTheMark(string charset)
    {
        Encoding encoding = Encoding.GetEncoding(charset);
        byte[] bytes = [.. encoding.GetPreamble(), .. encoding.GetBytes("{}")];
        using var client = CreateClient(new ByteArrayContent(bytes));
        using var worker = new RequestWorker(client, useStoreProxy: false);

        Assert.Equal("{}", await worker.GetReleaseJsonAsync(SourceUrl, budget: new(bytes.Length, Budget.Timeout)));
    }

    [Fact]
    public async Task ReleaseJsonPreservesTheHttpErrorStatus()
    {
        using var source = new ChunkedResponseStream("{}"u8.ToArray());
        using var content = new StreamContent(source);
        content.Headers.ContentLength = 5;
        using var client = new HttpClient(new ResponseHandler(content, HttpStatusCode.TooManyRequests));
        using var worker = new RequestWorker(client, useStoreProxy: false);

        HttpRequestException error = await Assert.ThrowsAsync<HttpRequestException>(
            () => worker.GetReleaseJsonAsync(SourceUrl, budget: Budget));

        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Equal(0, source.BytesRead);
    }

    [Fact]
    public async Task ReleaseJsonDeadlineAppliesAfterHeaders()
    {
        var waitingForBody = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = CreateClient(new StreamContent(new ChunkedResponseStream("{"u8.ToArray(), waitingForBody)));
        using var worker = new RequestWorker(client, useStoreProxy: false);
        var budget = new RequestWorker.ResponseBudget(4, TimeSpan.FromSeconds(1));

        await Assert.ThrowsAsync<TimeoutException>(() => worker.GetReleaseJsonAsync(SourceUrl, budget: budget));

        Assert.True(waitingForBody.Task.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task InterruptedArchiveKeepsThePreviousCacheAndRemovesTheTemporaryFile(
        bool cancel, bool expire)
    {
        using var scratch = new ArchiveScratchDirectory();
        string target = Directory.CreateDirectory(Path.Combine(scratch.Path, "Repo")).FullName;
        string original = Path.Combine(target, "init.json");
        await File.WriteAllTextAsync(original, "previous catalogue");
        var waitingForBody = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var content = new StreamContent(new ChunkedResponseStream(
            cancel || expire ? [1, 2] : [1, 2, 3, 4, 5], cancel || expire ? waitingForBody : null));
        using var client = CreateClient(content);
        using var worker = new RequestWorker(client, useStoreProxy: false);
        using var cancellation = new CancellationTokenSource();
        var budget = expire ? new RequestWorker.ResponseBudget(4, TimeSpan.FromSeconds(1)) : Budget;

        Task transfer = StoreRepositoryDownloader.WithTemporaryArchiveAsync(
            scratch.Path, (path, openDestination) => worker.DownloadRepositoryArchiveAsync(
                SourceUrl, path, openDestination, token: null, useStoreUserAgent: false,
                budget: budget, cancellationToken: cancellation.Token),
            stream => StoreRepositoryDownloader.ReplaceCacheFromArchive(stream, target));

        if (cancel)
        {
            await waitingForBody.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transfer);
        }
        else if (expire)
        {
            await Assert.ThrowsAsync<TimeoutException>(() => transfer);
            Assert.True(waitingForBody.Task.IsCompletedSuccessfully);
        }
        else
        {
            await AssertResponseTooLargeAsync(transfer);
        }

        Assert.Equal("previous catalogue", await File.ReadAllTextAsync(original));
        Assert.Equal(new[] { target }, Directory.GetFileSystemEntries(scratch.Path));
    }

    [Fact]
    public async Task CompleteArchiveRefreshPublishesTheCatalogueAndRemovesTheTemporaryFile()
    {
        using var scratch = new ArchiveScratchDirectory();
        string target = Directory.CreateDirectory(Path.Combine(scratch.Path, "Repo")).FullName;
        await File.WriteAllTextAsync(Path.Combine(target, "old.json"), "previous catalogue");
        using var fixture = new MemoryStream();
        using (var zip = new ZipArchive(fixture, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("main/init.json").Open());
            writer.Write("{}");
        }
        byte[] bytes = fixture.ToArray();
        using var client = CreateClient(new ByteArrayContent(bytes));
        client.MaxResponseContentBufferSize = 1;
        using var worker = new RequestWorker(client, useStoreProxy: false);

        await StoreRepositoryDownloader.WithTemporaryArchiveAsync(
            scratch.Path, (path, openDestination) => worker.DownloadRepositoryArchiveAsync(
                SourceUrl, path, openDestination, token: null, useStoreUserAgent: false,
                budget: new(bytes.Length, Budget.Timeout)),
            stream => StoreRepositoryDownloader.ReplaceCacheFromArchive(stream, target));

        Assert.Equal("{}", await File.ReadAllTextAsync(Path.Combine(target, "init.json")));
        Assert.False(File.Exists(Path.Combine(target, "old.json")));
        Assert.Equal(new[] { target }, Directory.GetFileSystemEntries(scratch.Path));
    }

    private static async Task AssertResponseTooLargeAsync(Task transfer)
    {
        HttpRequestException error = await Assert.ThrowsAsync<HttpRequestException>(() => transfer);
        Assert.Equal(HttpRequestError.ConfigurationLimitExceeded, error.HttpRequestError);
    }

    private static Task DownloadArchiveAsync(RequestWorker worker, Func<Stream> openDestination) =>
        worker.DownloadRepositoryArchiveAsync(SourceUrl, Path.GetTempPath(), openDestination,
            token: null, useStoreUserAgent: false, budget: Budget);

    private static HttpClient CreateClient(HttpContent content) => new(new ResponseHandler(content));

    private sealed class ResponseHandler(HttpContent content, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = content });
    }

    private sealed class ChunkedResponseStream(byte[] content, TaskCompletionSource? waitingForBody = null)
        : MemoryStream(content)
    {
        public override bool CanSeek => false;
        public int BytesRead { get; private set; }
        public HashSet<CancellationToken> ReadTokens { get; } = [];

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadTokens.Add(cancellationToken);
            int read = await base.ReadAsync(buffer[..Math.Min(buffer.Length, 2)], cancellationToken);
            BytesRead += read;
            if (read == 0 && waitingForBody is not null)
            {
                waitingForBody.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return read;
        }
    }

    private sealed class ArchiveScratchDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("cdpiui-response-budget-tests-");
        public string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(recursive: true);
    }
}
