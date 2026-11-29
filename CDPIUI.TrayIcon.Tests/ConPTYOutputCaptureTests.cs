using CDPIUI.TrayIcon.Helper.Basic;
using static CDPIUI.TrayIcon.Helper.Basic.ConPTYNativeMethods;

namespace CDPIUI.TrayIcon.Tests;

public sealed class ConPTYOutputCaptureTests
{
    [Fact]
    public async Task ASignaledProcessCompletesTheCaptureWait()
    {
        int waits = 0;
        await ConPTYOutputCapture.WaitForCaptureExitAsync(() =>
        {
            waits++;
            return WAIT_OBJECT_0;
        }, CancellationToken.None);
        Assert.Equal(1, waits);
    }

    [Fact]
    public async Task AFailedWaitIsAReportedCaptureError()
    {
        const uint waitFailed = 0xffffffff;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ConPTYOutputCapture.WaitForCaptureExitAsync(() => waitFailed, CancellationToken.None));
        Assert.Contains("0xFFFFFFFF", error.Message);
    }

    [Fact]
    public async Task CleanupWaitsForExitAndRequestsTerminationOnlyOnceAfterAnInitialFailure()
    {
        const uint waitFailed = 0xffffffff;
        var waits = new Queue<uint>([waitFailed, WAIT_TIMEOUT, WAIT_TIMEOUT, WAIT_OBJECT_0]);
        var allowFinalWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int terminationRequests = 0;

        Task confirming = ConPTYOutputCapture.ConfirmCaptureExitAsync(
            () => waits.Dequeue(), () => terminationRequests++,
            () => waits.Count == 1 ? allowFinalWait.Task : Task.CompletedTask);

        Assert.Single(waits);
        Assert.Equal(1, terminationRequests);
        Assert.False(confirming.IsCompleted);

        allowFinalWait.SetResult();
        await confirming;
        Assert.Empty(waits);
        Assert.Equal(1, terminationRequests);
    }

    [Fact]
    public async Task AStillRunningProcessCanCancelTheCaptureWait()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ConPTYOutputCapture.WaitForCaptureExitAsync(() => WAIT_TIMEOUT, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }
}
