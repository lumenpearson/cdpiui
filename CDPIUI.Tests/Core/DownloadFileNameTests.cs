using CDPIUI.Core.Store.Network;

namespace CDPIUI.Tests.Core;

public sealed class DownloadFileNameTests
{
    [Theory]
    [InlineData("winws")]
    [InlineData("installer.v2")]
    [InlineData("ProxiFyre")]
    public void PlainNameIsAccepted(string name) => Assert.True(DownloadWorker.IsPlainFileName(name));

    [Fact]
    public void NamedDownloadReplacesItsExistingRegularFile()
    {
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("cdpiui-download-copy-");
        try
        {
            string source = Path.Combine(scratch.FullName, "download.tmp");
            string itemFolder = scratch.CreateSubdirectory("item").FullName;
            string expected = Path.Combine(itemFolder, "edannotationfile.json");
            File.WriteAllText(source, "new annotation");
            File.WriteAllText(expected, "previous annotation");

            string actual = DownloadWorker.CopyDownloadedFile(source, itemFolder, "https://example.com/annotation.json",
                executableFileName: null, filetype: ".json", filename: "edannotationfile");

            Assert.Equal(expected, actual);
            Assert.Equal("new annotation", File.ReadAllText(expected));
            Assert.Equal("new annotation", File.ReadAllText(source));
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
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
