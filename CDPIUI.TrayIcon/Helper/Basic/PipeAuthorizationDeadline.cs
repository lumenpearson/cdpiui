namespace CDPIUI.TrayIcon.Helper.Basic;

internal sealed class PipeAuthorizationDeadline
{
    private const int Pending = 0;
    private const int Authorized = 1;
    private const int Finished = 2;

    private int _state;

    public bool IsAuthorized => Volatile.Read(ref _state) == Authorized;

    public bool TryAuthorize() =>
        Interlocked.CompareExchange(ref _state, Authorized, Pending) is Pending or Authorized;

    public void RevokeAuthorization() => Interlocked.CompareExchange(ref _state, Pending, Authorized);

    public async Task RunAsync(
        Func<Task> receive, Action disconnect, TimeSpan timeout, TimeProvider clock)
    {
        var expired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var timer = clock.CreateTimer(_ =>
        {
            if (Interlocked.CompareExchange(ref _state, Finished, Pending) == Pending)
                expired.TrySetResult(true);
        }, null, timeout, Timeout.InfiniteTimeSpan);

        Task disconnectOnExpiry = DisconnectOnExpiryAsync();
        try
        {
            await receive();
        }
        finally
        {
            // If expiry already won, its disconnect must finish before the next connection.
            if (Interlocked.Exchange(ref _state, Finished) != Finished)
                expired.TrySetResult(false);

            await disconnectOnExpiry;
        }

        async Task DisconnectOnExpiryAsync()
        {
            if (await expired.Task.ConfigureAwait(false))
                disconnect();
        }
    }
}
