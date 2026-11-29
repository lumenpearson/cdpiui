using CDPIUI.TrayIcon.Helper;

namespace CDPIUI.TrayIcon.Tests;

public sealed class DesktopUserCommandLineTests
{
    private const string Executable = @"D:\Program Files\CDPI UI\CDPIUI.exe";

    [Theory]
    [InlineData(1023, true)]
    [InlineData(1024, true)]
    [InlineData(1025, false)]
    public void ChecksTheFullCommandLine(int length, bool fits)
    {
        const string FolderSymbol = "🗂";
        string padding = new('a', length - Executable.Length - 3 - FolderSymbol.Length);
        string arguments = padding + FolderSymbol;

        string? commandLine = RunHelper.BuildDesktopUserCommandLine(Executable, arguments);

        Assert.Equal(fits ? $"\"{Executable}\" {arguments}" : null, commandLine);
    }

    [Fact]
    public void PreservesQuotedUnicodeArgumentsAndTheirOrder()
    {
        const string Arguments = "\"D:\\Imports\\План 🗂.cdpiconfig\" \"D:\\Imports\\Plan A.cdpiconfig\"";

        Assert.Equal($"\"{Executable}\" {Arguments}",
            RunHelper.BuildDesktopUserCommandLine(Executable, Arguments));
        Assert.Equal($"\"{Executable}\" ",
            RunHelper.BuildDesktopUserCommandLine(Executable, string.Empty));
    }
}
