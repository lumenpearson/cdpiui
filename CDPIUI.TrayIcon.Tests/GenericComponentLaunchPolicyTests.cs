using CDPIUI.TrayIcon.Helper;

namespace CDPIUI.TrayIcon.Tests;

public class GenericComponentLaunchPolicyTests
{
    private readonly string _applicationDirectory = Path.Combine(Path.GetTempPath(), "CDPI UI");

    [Theory]
    [InlineData("Update.exe")]
    [InlineData("CDPIUI_TrayIcon.exe")]
    [InlineData("EditHostFile.exe")]
    [InlineData("CDPIUI_ElevatedLauncher.exe")]
    public void ApplicationExecutableIsRejected(string fileName)
    {
        Assert.False(ExecutableTrust.IsGenericComponentExecutableAllowed(
            Path.Combine(_applicationDirectory, fileName),
            _applicationDirectory));
    }

    [Fact]
    public void TraversalToApplicationExecutableIsRejected()
    {
        Assert.False(ExecutableTrust.IsGenericComponentExecutableAllowed(
            Path.Combine(_applicationDirectory, "Store", "..", "Update.exe"),
            _applicationDirectory));
    }

    [Fact]
    public void ReservedUpdaterNameInStoreIsRejected()
    {
        Assert.False(ExecutableTrust.IsGenericComponentExecutableAllowed(
            Path.Combine(_applicationDirectory, "Store", "Items", "component", "Update.exe"),
            _applicationDirectory));
    }

    [Fact]
    public void StoreComponentExecutableIsAllowed()
    {
        Assert.True(ExecutableTrust.IsGenericComponentExecutableAllowed(
            Path.Combine(_applicationDirectory, "Store", "Items", "component", "winws.exe"),
            _applicationDirectory));
    }
}
