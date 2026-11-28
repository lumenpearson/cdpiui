using CDPIUI.Helper;

namespace CDPIUI.Tests.UI;

public sealed class StoreLicenseLinkTests : IDisposable
{
    private readonly string _scratch = Directory.CreateTempSubdirectory("CDPIUI-license-").FullName;
    private string RepositoryRoot => Path.Combine(_scratch, "Repo");
    private string ItemsRoot => Path.Combine(_scratch, "Items");

    [Theory]
    [InlineData("https://example.test/license", "https://example.test/license")]
    [InlineData("$OPENINBROWSER(http://example.test/license)", "http://example.test/license")]
    [InlineData("$OPENINBROWSER(https://example.test/license(v2))", "https://example.test/license(v2)")]
    [InlineData("mailto:licenses@example.test", "mailto:licenses@example.test")]
    [InlineData("tg://resolve?domain=example", "tg://resolve/?domain=example")]
    public async Task AllowedLinksReachTheBrowserRecorder(string source, string expected)
    {
        var opened = await RecordAsync(source);

        Assert.Equal(new[] { expected }, opened.Browser);
        Assert.Empty(opened.Text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("example-license:marker")]
    [InlineData("$OPENINBROWSER(example-license:marker)")]
    [InlineData("file:///missing/license.txt")]
    [InlineData("$OPENINBROWSER(file:///missing/license.txt)")]
    [InlineData("$OPENINBROWSER(https://example.test/license) extra")]
    [InlineData("$GETSRDIREXTRA()/license.txt")]
    [InlineData("license.txt")]
    public async Task UnsupportedOrMalformedTargetsReachNeitherRecorder(string? source)
    {
        var opened = await RecordAsync(source);

        Assert.Empty(opened.Browser);
        Assert.Empty(opened.Text);
    }

    [Theory]
    [InlineData("$GETSRDIR()/AddOns/My AddOn/LICENSE.txt", true)]
    [InlineData("$GETSRDIR/AddOns/My AddOn/LICENSE.txt", true)]
    [InlineData("$GETCURRENTDIR()/Example/COPYING", false)]
    [InlineData("$GETCURRENTDIR/Example/COPYING", false)]
    [InlineData(null, true)]
    public async Task ExistingStoreLicenseTextReachesOnlyTheTextRecorder(string? source, bool fromRepository)
    {
        string path = fromRepository
            ? WriteFixture(RepositoryRoot, "AddOns/My AddOn/LICENSE.txt")
            : WriteFixture(ItemsRoot, "Example/COPYING");

        var opened = await RecordAsync(source ?? path);

        Assert.Empty(opened.Browser);
        Assert.Equal(new[] { path }, opened.Text);
    }

    [Fact]
    public async Task OtherFilesAndMissingTextReachNeitherRecorder()
    {
        WriteFixture(RepositoryRoot, "marker.bin");
        string otherText = WriteFixture(_scratch, "other/LICENSE.txt");

        foreach (string source in new[] { "$GETSRDIR()/marker.bin", "$GETSRDIR()/missing.txt", otherText })
        {
            var opened = await RecordAsync(source);

            Assert.Empty(opened.Browser);
            Assert.Empty(opened.Text);
        }
    }

    private async Task<(List<string> Browser, List<string> Text)> RecordAsync(string? source)
    {
        var browser = new List<string>();
        var text = new List<string>();
        await StoreLicenseLink.OpenAsync(source, RepositoryRoot, ItemsRoot, uri =>
        {
            browser.Add(uri);
            return Task.CompletedTask;
        }, text.Add);
        return (browser, text);
    }

    private static string WriteFixture(string directory, string relativePath)
    {
        string path = Path.GetFullPath(Path.Combine(directory, relativePath));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "Sample license text");
        return path;
    }

    public void Dispose() => Directory.Delete(_scratch, recursive: true);
}
