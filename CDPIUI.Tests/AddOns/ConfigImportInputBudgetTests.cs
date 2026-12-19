using System.Text;
using CDPIUI.AddOns.ConfigImport;

namespace CDPIUI.Tests.AddOns;

public sealed class ConfigImportInputBudgetTests : IDisposable
{
    private static readonly ConfigImportTarget ByeDpi = new("BYEDPI", "ByeDPI", "ciadpi", "1.0");
    private static readonly ConfigImportTarget Zapret = new("ZAPRET", "Zapret", "winws", "1.0");
    private readonly string _directory = Directory.CreateTempSubdirectory("cdpiui-import-budget-").FullName;

    [Theory]
    [InlineData("config.bat", "ciadpi.exe --split 1")]
    [InlineData("config.cmd", "ciadpi.exe --split 1")]
    [InlineData("config.txt", "ciadpi.exe --split 1")]
    [InlineData("config.json", """{"target":["BYEDPI"],"startup_string":"--split 1"}""")]
    public void DirectSourceIsAcceptedAtTheByteLimit(string fileName, string content)
    {
        string path = WriteFile(fileName, content);
        int bytes = Encoding.UTF8.GetByteCount(content);
        var preview = new ConfigImportPreview(new(bytes, bytes, 1, bytes));

        ConfigImportPreviewResult result = preview.Analyze(path, [ByeDpi], string.Empty);

        Assert.True(result.TargetWasDetected);
        Assert.True(result.Result.IsSuccessful);
        Assert.Equal("--split 1", result.Result.Config!.startup_string);
    }

    [Theory]
    [InlineData("config.bat")]
    [InlineData("config.cmd")]
    [InlineData("config.txt")]
    [InlineData("config.json")]
    public void DirectSourceIsRejectedBeforeMatchingWhenOverTheByteLimit(string fileName)
    {
        string path = WriteFile(fileName, "small fixture");
        var preview = new ConfigImportPreview(new(12, 100, 4, 100));

        var error = Assert.Throws<ConfigImportInputLimitException>(
            () => preview.Analyze(path, [ByeDpi], string.Empty));

        Assert.Equal(path, error.InputPath);
        Assert.Equal(new[] { path }, Directory.GetFiles(_directory));
    }

    [Fact]
    public void SelectedSourcesShareTheCumulativeByteBudget()
    {
        const string content = "ciadpi.exe --split 1";
        string first = WriteFile("first.bat", content);
        string second = WriteFile("second.cmd", content);
        var preview = new ConfigImportPreview(new(20, 39, 2, 100));

        Assert.True(preview.Analyze(first, [ByeDpi], string.Empty).Result.IsSuccessful);
        var error = Assert.Throws<ConfigImportInputLimitException>(
            () => preview.Analyze(second, [ByeDpi], string.Empty));

        Assert.Equal(second, error.InputPath);
        Assert.True(new ConfigImportPreview(new(20, 39, 2, 100))
            .Analyze(second, [ByeDpi], string.Empty).Result.IsSuccessful);
    }

    [Fact]
    public void RepeatedSelectionsCountAsSeparateSources()
    {
        string path = WriteFile("config.cmd", "ciadpi.exe --split 1");
        var preview = new ConfigImportPreview(new(20, 100, 1, 100));

        Assert.True(preview.Analyze(path, [ByeDpi], string.Empty).Result.IsSuccessful);
        Assert.Throws<ConfigImportInputLimitException>(() => preview.Analyze(path, [ByeDpi], string.Empty));
    }

    [Theory]
    [InlineData("ciadpi.exe @options.txt", "--split 1", false)]
    [InlineData("winws.exe @options.txt", "--dpi-desync=fake", true)]
    [InlineData("call options.cmd\nwinws.exe --dpi-desync=%OPT%", "set OPT=fake", true)]
    public void NestedInputsShareTheSourceFileBudget(string script, string options, bool isZapret)
    {
        string path = WriteFile("config.bat", script);
        string nested = WriteFile(script.StartsWith("call ", StringComparison.Ordinal) ? "options.cmd" : "options.txt", options);
        ConfigImportTarget target = isZapret ? Zapret : ByeDpi;
        var preview = new ConfigImportPreview(new(100, 200, 1, 200));

        var error = Assert.Throws<ConfigImportInputLimitException>(
            () => preview.Analyze(path, [target], string.Empty));

        Assert.Equal(nested, error.InputPath);
        Assert.Equal(2, Directory.GetFiles(_directory).Length);
    }

    [Fact]
    public void ZapretIncludeIsReadOnceForDetectionAndParsing()
    {
        string path = WriteFile("config.bat", "winws.exe @options.txt");
        WriteFile("options.txt", "--dpi-desync=fake");
        var preview = new ConfigImportPreview(new(22, 39, 2, 39));

        ConfigImportPreviewResult result = preview.Analyze(path, [Zapret], string.Empty);

        Assert.True(result.Result.IsSuccessful);
        Assert.Equal("--dpi-desync=fake", result.Result.Config!.startup_string);
    }

    [Fact]
    public void DecodedTextBudgetCountsUtf16UnitsAcrossFiles()
    {
        const string content = "# Config: Café 🙂\nciadpi.exe --split 1";
        string first = WriteFile("first.txt", content);
        string second = WriteFile("second.txt", content);
        var preview = new ConfigImportPreview(new(100, 200, 2, content.Length * 2 - 1));

        var accepted = preview.Analyze(first, [ByeDpi], string.Empty);
        Assert.True(accepted.Result.IsSuccessful);
        Assert.Equal("Café 🙂", accepted.Result.Config!.name);
        var error = Assert.Throws<ConfigImportInputLimitException>(
            () => preview.Analyze(second, [ByeDpi], string.Empty));

        Assert.Equal(second, error.InputPath);
    }

    [Theory]
    [InlineData(1200)]
    [InlineData(1201)]
    [InlineData(12000)]
    [InlineData(12001)]
    public void JsonPreviewPreservesBomBasedDecoding(int codePage)
    {
        string path = Path.Combine(_directory, "config.json");
        var encoding = Encoding.GetEncoding(codePage);
        File.WriteAllText(path, """{"target":["BYEDPI"],"startup_string":"--split 1"}""", encoding);

        var result = new ConfigImportPreview().Analyze(path, [ByeDpi], string.Empty);

        Assert.True(result.TargetWasDetected);
        Assert.True(result.Result.IsSuccessful);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string WriteFile(string fileName, string content)
    {
        string path = Path.Combine(_directory, fileName);
        File.WriteAllText(path, content);
        return path;
    }
}
