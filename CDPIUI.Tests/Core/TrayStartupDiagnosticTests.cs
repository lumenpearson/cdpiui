using CDPIUI.Core.Communication;

namespace CDPIUI.Tests.Core;

public sealed class TrayStartupDiagnosticTests
{
    private static readonly string DirectoryPath = Path.Combine(Path.GetTempPath(), "cdpiui-startup-test");

    [Fact]
    public void RefusedPathDoesNotLaunchOrMisreportATimeout()
    {
        var errors = new List<string>();
        var launches = new List<string>();
        PipeClientService.RequestTrayStart(() => DirectoryPath,
            (_, _) => false, launches.Add, errors.Add);

        Assert.Empty(launches);
        Assert.Equal("Cannot start the elevated tray because the installation path did not pass the protection checks.",
            Assert.Single(errors));
    }

    [Fact]
    public void AllowedPathLaunchesTheCheckedHelperOnceWithoutAnError()
    {
        var errors = new List<string>();
        var launches = new List<string>();
        var checks = new List<(string Directory, string?[] Images)>();
        PipeClientService.RequestTrayStart(() => DirectoryPath,
            (directory, images) => { checks.Add((directory, images)); return true; }, launches.Add, errors.Add);

        var check = Assert.Single(checks);
        Assert.Equal(DirectoryPath, check.Directory);
        string launcher = Path.Combine(DirectoryPath, "CDPIUI_ElevatedLauncher.exe");
        Assert.Equal(new[] { Environment.ProcessPath, launcher, Path.Combine(DirectoryPath, "CDPIUI_TrayIcon.exe") },
            check.Images);
        Assert.Equal(launcher, Assert.Single(launches));
        Assert.Empty(errors);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExceptionReportsOneFailureAndDoesNotRetry(bool failDuringCheck)
    {
        var errors = new List<string>();
        int attempts = 0;
        PipeClientService.RequestTrayStart(() => DirectoryPath,
            (_, _) => failDuringCheck ? throw new IOException("test check") : true,
            _ => { attempts++; throw new IOException("test launch"); },
            errors.Add);

        Assert.Equal(failDuringCheck ? 0 : 1, attempts);
        Assert.Equal(failDuringCheck ? "Cannot start the tray: test check" : "Cannot start the tray: test launch",
            Assert.Single(errors));
    }
}
