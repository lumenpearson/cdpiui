using CDPIUI.Core.ComponentServices;

namespace CDPIUI.Tests.Core;

public class ProcessServiceTests
{
    [Theory]
    [InlineData("-p 1080", "-p 1080 --quiet")]
    [InlineData("-p 1080 --quiet", "-p 1080 --quiet")]
    [InlineData("--quiet -p 1080", "-p 1080 --quiet")]
    [InlineData("", "--quiet")]
    [InlineData("--quieter", "--quieter --quiet")]
    public void AppendQuietFlagKeepsSingleSeparatedFlag(string args, string expected)
    {
        Assert.Equal(expected, ProcessService.AppendQuietFlag(args));
    }

    private const int OutputLimit = 2_097_152;
    private const int RetainedOutputLength = OutputLimit / 2;
    private const string AnsiColor = "\u001b[31m";

    [Fact]
    public void ReplaceOutputRetainsLatestRawAndCleanedText()
    {
        var service = new ProcessService();
        var appends = new List<(string Text, long Sequence)>();
        int resets = 0;
        service.OutputAppended += (text, sequence) => appends.Add((text, sequence));
        service.OutputReset += () => resets++;
        service.AddOutput("previous\u001b[");

        const string ending = "latest line";
        string text = new('x', OutputLimit);
        service.SetOutput(text + AnsiColor + ending);

        string raw = service.GetDefaultProcessOutput(out long rawSequence);
        string cleaned = service.GetProcessOutput(out long cleanedSequence);
        Assert.Equal(RetainedOutputLength, raw.Length);
        Assert.Equal(RetainedOutputLength, cleaned.Length);
        Assert.Equal(new string('x', RetainedOutputLength - AnsiColor.Length - ending.Length) + AnsiColor + ending, raw);
        Assert.Equal(new string('x', RetainedOutputLength - ending.Length) + ending, cleaned);
        Assert.Equal(2L, rawSequence);
        Assert.Equal(2L, cleanedSequence);
        Assert.Equal(1, resets);
        Assert.Single(appends);

        service.AddOutput("mnext");

        Assert.Equal(("mnext", 3L), appends[1]);
        Assert.EndsWith(ending + "mnext", service.GetProcessOutput());
    }

    [Fact]
    public void ReplaceOutputKeepsCleanedTextAtItsOwnLimit()
    {
        var service = new ProcessService();
        string text = new('z', OutputLimit);

        service.SetOutput(AnsiColor + text);

        string raw = service.GetDefaultProcessOutput();
        string cleaned = service.GetProcessOutput();
        Assert.Equal(RetainedOutputLength, raw.Length);
        Assert.Equal(text[^RetainedOutputLength..], raw);
        Assert.Equal(OutputLimit, cleaned.Length);
        Assert.Equal(text, cleaned);

        service.AddOutput("+");

        Assert.Equal(text[^RetainedOutputLength..] + "+", service.GetDefaultProcessOutput());
        Assert.Equal(new string('z', RetainedOutputLength - 1) + "+", service.GetProcessOutput());

        service.SetOutput("new history");

        Assert.Equal("new history", service.GetDefaultProcessOutput());
        Assert.Equal("new history", service.GetProcessOutput());
    }

}
