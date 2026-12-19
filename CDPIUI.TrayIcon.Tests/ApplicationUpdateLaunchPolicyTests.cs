using CDPIUI.TrayIcon.Helper;

namespace CDPIUI.TrayIcon.Tests;

public class ApplicationUpdateLaunchPolicyTests
{
    private static readonly string InstallationDirectory = Path.Combine(Path.GetTempPath(), "cdpiui-policy-install");
    private static readonly string ComponentDirectory = Path.Combine(Path.GetTempPath(), "cdpiui-policy-component");

    [Theory]
    [InlineData("UPDATE.EXE")]
    [InlineData("_update.exe")]
    public void InstalledMaintenanceToolDoesNotUseComponentPolicy(string fileName)
    {
        string candidate = Path.Combine(InstallationDirectory, fileName);

        Assert.True(ApplicationUpdateLaunchPolicy.IsApplicationUpdater(
            candidate, InstallationDirectory, _ => throw new InvalidOperationException("The fixed path resolves the role.")));
    }

    [Fact]
    public void ASecondPathToTheInstalledToolUsesTheSameRole()
    {
        string selectedPath = Path.Combine(ComponentDirectory, "selected.exe");
        string installedPath = Path.Combine(InstallationDirectory, "Update.exe");
        var files = new Dictionary<string, (ulong Volume, ulong Low, ulong High)>(StringComparer.OrdinalIgnoreCase)
        {
            [selectedPath] = (1, 2, 3),
            [installedPath] = (1, 2, 3),
        };

        Assert.True(ApplicationUpdateLaunchPolicy.IsApplicationUpdater(
            selectedPath, InstallationDirectory, path => files.TryGetValue(path, out var identity) ? identity : null));
    }

    [Fact]
    public void IndependentFileHasADistinctIdentityButTheNameRemainsReserved()
    {
        string componentPath = Path.Combine(ComponentDirectory, "Update.exe");
        string installedPath = Path.Combine(InstallationDirectory, "Update.exe");
        var files = new Dictionary<string, (ulong Volume, ulong Low, ulong High)>(StringComparer.OrdinalIgnoreCase)
        {
            [componentPath] = (1, 2, 3),
            [installedPath] = (1, 2, 4),
        };

        Assert.False(ApplicationUpdateLaunchPolicy.IsApplicationUpdater(
            componentPath, InstallationDirectory, path => files.TryGetValue(path, out var identity) ? identity : null));
        Assert.False(ExecutableTrust.IsComponentNameAllowed(componentPath, InstallationDirectory));
    }
}
