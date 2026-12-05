using CDPIUI.TrayIcon.Helper;

namespace CDPIUI.TrayIcon.Tests;

public sealed class WinDivertServiceStopTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopSelectsOnlyTheRequestedServiceOperations(bool removeRegistration)
    {
        var commands = new List<string>();
        await ProcessManager.RunWinDivertStopAsync(removeRegistration, command =>
        {
            commands.Add(command);
            return Task.CompletedTask;
        });

        string[] expected = removeRegistration
            ? ["stop WinDivert", "delete WinDivert"]
            : ["stop WinDivert"];
        Assert.Equal(expected, commands);
    }
}
