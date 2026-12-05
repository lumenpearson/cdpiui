using CDPIUI.TrayIcon.Helper;

namespace CDPIUI.TrayIcon.Tests;

public sealed class AutorunAndMsiEntryPointTests
{
    private const string ProductAuthor = "CDPI UI Tray Icon";
    private const string Tray = @"C:\Protected\CDPIUI_TrayIcon.exe";
    private const string Launcher = @"C:\Protected\CDPIUI_ElevatedLauncher.exe";

    [Theory]
    [InlineData("Another author", Tray, "--autorun")]
    [InlineData(ProductAuthor, @"C:\Other\tool.exe", "--autorun")]
    [InlineData(ProductAuthor, Tray, "--custom")]
    [InlineData(ProductAuthor, Launcher, "hosts --autorun")]
    public void UnrecognizedTasksArePreservedWithoutInspectingTheirPaths(string author, string path, string arguments)
    {
        Assert.Equal(AutoStartManager.RepairAction.Preserve, AutoStartManager.GetRepairAction(
            author, path, arguments, Tray, _ => throw new InvalidOperationException("The task is not owned by CDPIUI.")));
    }

    [Fact]
    public void ProtectedLegacyTaskFromAnotherInstallationDoesNotNeedALauncher()
    {
        const string otherTray = @"C:\OlderProtected\CDPIUI_TrayIcon.exe";
        var inspected = new List<string>();

        Assert.Equal(AutoStartManager.RepairAction.Preserve, AutoStartManager.GetRepairAction(
            ProductAuthor, otherTray, "--autorun", Tray, path =>
            {
                inspected.Add(path);
                return path == otherTray;
            }));
        Assert.Equal(otherTray, Assert.Single(inspected));
    }

    [Theory]
    [InlineData(Tray, "--autorun", true, "Migrate")]
    [InlineData(Launcher, "tray --autorun", true, "Preserve")]
    [InlineData(Tray, "--autorun", false, "Disable")]
    [InlineData(Launcher, "tray --autorun", false, "Disable")]
    public void OnlyRecognizedTasksCanBeMigratedOrDisabled(
        string path, string arguments, bool protectedPath, string expected)
    {
        Assert.Equal(expected, AutoStartManager.GetRepairAction(ProductAuthor, path, arguments, Tray, _ => protectedPath).ToString());
    }

    [Fact]
    public void ProtectedLauncherTaskIsDisabledIfItsTrayIsUnprotected()
    {
        Assert.Equal(AutoStartManager.RepairAction.Disable, AutoStartManager.GetRepairAction(
            ProductAuthor, Launcher, "tray --autorun", Tray, path => path == Launcher));
    }

    [Theory]
    [InlineData(true, "--uninstall-cleanup", null, true)]
    [InlineData(false, "--uninstall-cleanup", null, false)]
    [InlineData(true, "--uninstall-cleanup", "--autorun", false)]
    [InlineData(true, "--UNINSTALL-CLEANUP", null, false)]
    [InlineData(true, "--autorun", null, false)]
    public void UninstallCleanupRequiresTheExactCommandAndSystemIdentity(
        bool isSystem, string first, string? second, bool expected)
    {
        string[] arguments = second is null ? [first] : [first, second];

        Assert.Equal(expected, global::Programm.IsMsiUninstallCleanup(arguments, isSystem));
    }
}
