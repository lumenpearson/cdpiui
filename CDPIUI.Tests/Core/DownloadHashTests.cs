using System.Net;
using CDPIUI.Core.Store.Network;
using CDPIUI.Shared.Logger;

namespace CDPIUI.Tests.Core;

public sealed class DownloadHashTests
{
    [Theory]
    [InlineData("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    [InlineData("BA7816BF 8F01CFEA 414140DE 5DAE2223 B00361A3 96177A9C B410FF61 F20015AD")]
    [InlineData("sha256:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    public async Task MatchingHashIsAccepted(string hash) => Assert.True(await MatchesSha256Async(hash));

    [Theory]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("ba7816bf")]
    public async Task OtherHashIsRejected(string hash) => Assert.False(await MatchesSha256Async(hash));

    private static async Task<bool> MatchesSha256Async(string hash)
    {
        using var body = new MemoryStream("abc"u8.ToArray());
        string? normalized = DownloadWorker.NormalizeSha256(hash);
        return normalized != null &&
            await DownloadWorker.MatchesPreparedSha256Async(body, normalized, CancellationToken.None);
    }

    [Theory]
    // Characters used to be dropped: "sha512:" kept "a512", and a typo became a mismatch.
    [InlineData("sha512:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    [InlineData("ba7816bf-8f01cfea-414140de-5dae2223-b00361a3-96177a9c-b410ff61-f20015ad")]
    [InlineData("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015az")]
    public void HashInAnotherFormatIsInvalid(string hash) => Assert.Null(DownloadWorker.NormalizeSha256(hash));

    [Fact]
    public async Task MalformedDeclaredHashIsRejectedBeforeRequest()
    {
        using var handler = new RecordingDownloadHandler();
        using var client = new HttpClient(handler, disposeHandler: false);
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("cdpiui-hash-preflight-");
        try
        {
            var requestWorker = new RequestWorker(client, useStoreProxy: false);
            var logger = new LoggerBase(actualPath: null, LogSelevirity.WARN);
            using var worker = new DownloadWorker("hash-preflight", CancellationToken.None, scratch.FullName, requestWorker, logger);

            bool result = await worker.DownloadAndExtractAsync(
                "https://example.invalid/catalogue-file.txt", Path.Combine(scratch.FullName, "output"),
                filetype: "temp", expectedSha256: "not-a-sha256");

            Assert.False(result);
            Assert.Equal("ERR_DOWNLOAD_HASH_MISMATCH", worker.LastError?.ErrorCode);
            Assert.Equal(0, handler.RequestCount);
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    private sealed class RecordingDownloadHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("ordinary catalogue file")
            });
        }
    }
}
