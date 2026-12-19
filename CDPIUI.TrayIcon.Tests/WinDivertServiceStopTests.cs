using CDPIUI.TrayIcon.Helper;

namespace CDPIUI.TrayIcon.Tests;

public sealed class WinDivertServiceStopTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConditionalStopPreservesRegistrationAndReportsTheCommandResult(bool succeeds)
    {
        var commands = new List<string>();
        bool result = await ProcessManager.StopWinDivertForConditionalTask(command =>
        {
            commands.Add(command);
            return Task.FromResult(succeeds);
        });

        Assert.Equal(succeeds, result);
        Assert.Equal(["stop WinDivert"], commands);
    }

    [Fact]
    public async Task ExplicitRecoveryStillRequestsRemovalAfterTheStop()
    {
        var commands = new List<string>();
        await ProcessManager.StopService(command =>
        {
            commands.Add(command);
            return Task.FromResult(true);
        });

        Assert.Equal(["stop WinDivert", "delete WinDivert"], commands);
    }
}
