namespace CDPIUI.TrayIcon.Helper.Basic;

internal static class PipeConnectionCleanup
{
    public static void Complete(
        IDisposable? pipe, Action? detachClient, Action notifyDisconnected, Action<string> reportWarning)
    {
        // Disconnect detaches the client even while it holds its handle. The deadline can finish it first.
        try
        {
            detachClient?.Invoke();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            reportWarning($"Cannot disconnect the pipe client: {ex.Message}");
        }

        try
        {
            pipe?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            reportWarning($"Cannot close the pipe connection: {ex.Message}");
        }

        try
        {
            notifyDisconnected();
        }
        catch (Exception ex)
        {
            reportWarning($"Disconnect notification failed: {ex.Message}");
        }
    }
}
