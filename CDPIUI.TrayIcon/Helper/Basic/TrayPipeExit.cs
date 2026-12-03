namespace CDPIUI.TrayIcon.Helper.Basic;

internal sealed class TrayPipeExit
{
    internal bool IsRequested { get; private set; }

    // Both admission and Tray icon activation run on the owner's UI thread.
    internal bool TryRequest()
    {
        if (IsRequested)
            return false;

        IsRequested = true;
        return true;
    }

    internal static async Task DrainAsync(
        Func<CancellationToken, Task<bool>> closeGui, Func<Task> stopListener, TimeSpan timeout, Action<string> warn)
    {
        using var deadline = new CancellationTokenSource(timeout);
        string phase = "GUI connection";
        try
        {
            // Stopping the listener disconnects the peer and can discard unread messages.
            if (!await closeGui(deadline.Token).WaitAsync(deadline.Token))
            {
                warn("Cannot confirm that the GUI connection closed during Tray exit.");
                return;
            }

            deadline.Token.ThrowIfCancellationRequested();
            phase = "Tray pipe listener";
            await stopListener().WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            warn($"Timed out waiting for the {phase} during Tray exit.");
        }
        catch (Exception exception)
        {
            warn($"Cannot complete the {phase} during Tray exit: {exception.Message}");
        }
    }
}
