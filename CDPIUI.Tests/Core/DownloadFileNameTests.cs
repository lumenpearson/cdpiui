using System.IO.Compression;
using System.Net;
using CDPIUI.Core.Store.Network;
using CDPIUI.Shared.Logger;

namespace CDPIUI.Tests.Core;

public sealed class DownloadFileNameTests
{
    [Theory]
    [InlineData("winws")]
    [InlineData("installer.v2")]
    [InlineData("ProxiFyre")]
    public void PlainNameIsAccepted(string name) => Assert.True(DownloadWorker.IsPlainFileName(name));

    [Fact]
    public async Task NamedDownloadReplacesItsExistingRegularFile()
    {
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("cdpiui-download-copy-");
        try
        {
            string itemFolder = scratch.CreateSubdirectory("item").FullName;
            string staging = scratch.CreateSubdirectory("staging").FullName;
            string expected = Path.Combine(itemFolder, "edannotationfile.json");
            File.WriteAllText(expected, "previous annotation");
            using var client = new HttpClient(new DownloadHandler(new StringContent("new annotation")));
            var request = new RequestWorker(client, useStoreProxy: false);
            var logger = new LoggerBase(actualPath: null, LogSelevirity.WARN);
            using var worker = new DownloadWorker("named-asset", CancellationToken.None, staging, request, logger);

            bool applied = await worker.DownloadAndExtractAsync("https://example.invalid/annotation.json",
                itemFolder, executableFileName: null, filetype: ".json", filename: "edannotationfile");

            Assert.True(applied);
            Assert.Equal("new annotation", File.ReadAllText(expected));
            Assert.Empty(Directory.GetFileSystemEntries(staging));
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RequiredPatchArchiveUsesAndReleasesItsDownloadStage()
    {
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("cdpiui-patch-download-");
        try
        {
            string staging = scratch.CreateSubdirectory("staging").FullName;
            string output = scratch.CreateSubdirectory("required").FullName;
            using var archiveBytes = new MemoryStream();
            using (var archive = new ZipArchive(archiveBytes, ZipArchiveMode.Create, leaveOpen: true))
            using (var entry = new StreamWriter(archive.CreateEntry("ordinary.txt").Open()))
                entry.Write("ordinary patch data");
            archiveBytes.Position = 0;
            using var client = new HttpClient(new DownloadHandler(new StreamContent(archiveBytes)));
            var request = new RequestWorker(client, useStoreProxy: false);
            var logger = new LoggerBase(actualPath: null, LogSelevirity.WARN);
            using var worker = new DownloadWorker("required-patch", CancellationToken.None, staging, request, logger);

            bool applied = await worker.DownloadAndExtractAsync("https://example.invalid/dependency.cdpipatch",
                output, extractArchive: true, extractRootFolder: "/", executableFileName: null, filetype: "archive");

            Assert.True(applied);
            Assert.Equal("ordinary patch data", File.ReadAllText(Path.Combine(output, "ordinary.txt")));
            Assert.Empty(Directory.GetFileSystemEntries(staging));
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    private sealed class DownloadHandler(HttpContent content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content,
            });
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("..\\..\\Startup\\x")]
    [InlineData("../x")]
    [InlineData("sub\\x")]
    [InlineData("C:\\Windows\\x")]
    [InlineData("x\0")]
    public void PathIsRejected(string name) => Assert.False(DownloadWorker.IsPlainFileName(name));
}
