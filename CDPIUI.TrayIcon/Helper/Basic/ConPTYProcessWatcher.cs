using static CDPIUI.TrayIcon.Helper.Basic.ConPTYNativeMethods;

namespace CDPIUI.TrayIcon.Helper.Basic;

/// <summary>
/// Ends the run of a pseudo console process when the process exits.
/// </summary>
internal static class ConPTYProcessWatcher
{
    // Cancels the source of its own run: the field may already hold the source of a newer run.
    public static async Task CancelOnExitAsync(PROCESS_INFORMATION pi, CancellationTokenSource cancellationTokenSource)
    {
        while (!cancellationTokenSource.IsCancellationRequested)
        {
            if (!ProcessAliveCheck(pi))
            {
                TryCancel(cancellationTokenSource);
                break;
            }
        }
        await Task.CompletedTask;
    }

    // A timeout or failed wait does not prove that an owned process exited.
    internal static async Task WaitForConfirmedExitAsync(Func<uint> readWaitResult, Func<Task> retryDelay)
    {
        while (readWaitResult() != WAIT_OBJECT_0)
            await retryDelay();
    }

    // The watcher can still be in its own native wait. Finish it before closing the shared handle.
    internal static async Task<Exception?> ReleaseAfterConfirmedExitAsync(
        Func<uint> readWaitResult, Func<Task> retryDelay, Task? watcher, Action release)
    {
        await WaitForConfirmedExitAsync(readWaitResult, retryDelay);

        try
        {
            if (watcher != null)
                await watcher;
            return null;
        }
        catch (Exception error)
        {
            return error;
        }
        finally
        {
            release();
        }
    }

    public static void TryCancel(CancellationTokenSource? cancellationTokenSource)
    {
        try
        {
            cancellationTokenSource?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // A newer run replaced and disposed it; that run ended this process already.
        }
    }

    private static bool ProcessAliveCheck(PROCESS_INFORMATION pi)
    {
        switch (WaitForSingleObject(pi.hProcess, 2000))
        {
            case WAIT_OBJECT_0:
                return false;

            case WAIT_TIMEOUT:
                return true;
            default:
                // WAIT_FAILED: the handle is closed. Reporting it as alive spun the check
                // loop without any wait.
                return false;
        }
    }
}
