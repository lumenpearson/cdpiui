using CDPIUI.TrayIcon.Helper.Basic;
using static CDPIUI.TrayIcon.Helper.Basic.ConPTYNativeMethods;

namespace CDPIUI.TrayIcon.Tests;

public sealed class ConPTYProcessWatcherTests
{
    [Fact]
    public async Task ReleaseWaitsForConfirmedExitAndTheExistingWatcher()
    {
        const uint waitFailed = 0xffffffff;
        var results = new Queue<uint>([WAIT_TIMEOUT, waitFailed, WAIT_OBJECT_0]);
        var watcher = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int waits = 0;
        int releases = 0;

        Task<Exception?> finishing = ConPTYProcessWatcher.ReleaseAfterConfirmedExitAsync(
            readWaitResult: () =>
            {
                Assert.Equal(0, releases);
                return results.Dequeue();
            },
            retryDelay: () =>
            {
                waits++;
                return Task.CompletedTask;
            },
            watcher: watcher.Task,
            release: () => releases++);

        Assert.Empty(results);
        Assert.Equal(2, waits);
        Assert.Equal(0, releases);
        Assert.False(finishing.IsCompleted);

        watcher.SetResult();
        Assert.Null(await finishing);
        Assert.Equal(1, releases);
    }

    [Fact]
    public async Task FaultedWatcherReportsItsErrorAndStillReleases()
    {
        var failure = new IOException("Watcher failed");
        int releases = 0;

        Exception? error = await ConPTYProcessWatcher.ReleaseAfterConfirmedExitAsync(
            () => WAIT_OBJECT_0,
            () => throw new InvalidOperationException("A signaled process needs no retry"),
            Task.FromException(failure),
            () => releases++);

        Assert.Same(failure, error);
        Assert.Equal(1, releases);
    }
}
