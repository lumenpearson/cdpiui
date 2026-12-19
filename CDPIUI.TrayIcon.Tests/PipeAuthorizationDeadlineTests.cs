using CDPIUI.TrayIcon.Helper.Basic;

namespace CDPIUI.TrayIcon.Tests;

public sealed class PipeAuthorizationDeadlineTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task ExpirationFinishesThePendingConnectionAndAllowsTheNextConnection()
    {
        var clock = new ManualTimeProvider();
        var connection = new InMemoryConnection();
        var authorization = new PipeAuthorizationDeadline();
        Task session = RunSessionAsync(authorization, connection, clock);

        Assert.False(session.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(14));
        Assert.False(session.IsCompleted);
        Assert.Empty(connection.Events);

        clock.Advance(TimeSpan.FromSeconds(1));
        await session.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(authorization.TryAuthorize());
        Assert.Equal(new[] { "disconnect", "cancel receive", "dispose", "notify" }, connection.Events);

        var replacement = new InMemoryConnection();
        var replacementAuthorization = new PipeAuthorizationDeadline();
        Task replacementSession = RunSessionAsync(replacementAuthorization, replacement, clock);

        Assert.True(replacementAuthorization.TryAuthorize());
        replacement.Deliver("ordinary output");
        replacement.Finish();
        await replacementSession;

        Assert.Equal(new[] { "ordinary output", "dispose", "notify" }, replacement.Events);
    }

    [Fact]
    public async Task AuthorizationPreservesAConnectionWhenItsDeadlineArrives()
    {
        var clock = new ManualTimeProvider();
        var connection = new InMemoryConnection();
        var authorization = new PipeAuthorizationDeadline();
        Task session = RunSessionAsync(authorization, connection, clock);

        Assert.True(authorization.TryAuthorize());
        clock.Advance(Timeout);

        Assert.True(authorization.IsAuthorized);
        Assert.False(session.IsCompleted);
        connection.Deliver("ordinary output");
        connection.Finish();
        await session;

        Assert.Equal(new[] { "ordinary output", "dispose", "notify" }, connection.Events);
    }

    [Fact]
    public async Task AnOldDeadlineDoesNotActOnAReplacementConnection()
    {
        var clock = new ManualTimeProvider();
        var connection = new InMemoryConnection();
        var authorization = new PipeAuthorizationDeadline();
        Task session = RunSessionAsync(authorization, connection, clock);
        ManualTimer oldTimer = clock.Timer;

        connection.Finish();
        await session;

        var replacement = new InMemoryConnection();
        var replacementAuthorization = new PipeAuthorizationDeadline();
        Task replacementSession = RunSessionAsync(replacementAuthorization, replacement, clock);

        oldTimer.FireQueuedCallback();

        Assert.True(oldTimer.WasDisposed);
        Assert.False(replacementSession.IsCompleted);
        Assert.Equal(new[] { "dispose", "notify" }, connection.Events);
        Assert.Empty(replacement.Events);

        Assert.True(replacementAuthorization.TryAuthorize());
        replacement.Finish();
        await replacementSession;
    }

    private static async Task RunSessionAsync(
        PipeAuthorizationDeadline authorization, InMemoryConnection connection, TimeProvider clock)
    {
        try
        {
            await authorization.RunAsync(connection.RunAsync, connection.Disconnect, Timeout, clock);
        }
        finally
        {
            PipeConnectionCleanup.Complete(connection, null, connection.NotifyDisconnected,
                warning => throw new InvalidOperationException(warning));
        }
    }

    private sealed class InMemoryConnection : IDisposable
    {
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> Events { get; } = [];

        public async Task RunAsync()
        {
            try
            {
                await _finished.Task;
            }
            catch (OperationCanceledException) when (_finished.Task.IsCanceled)
            {
                Events.Add("cancel receive");
            }
        }

        public void Deliver(string message) => Events.Add(message);

        public void Finish() => _finished.SetResult();

        public void Disconnect()
        {
            Events.Add("disconnect");
            _finished.TrySetCanceled();
        }

        public void Dispose() => Events.Add("dispose");

        public void NotifyDisconnected() => Events.Add("notify");
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        public ManualTimer Timer { get; private set; } = null!;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Timer = new ManualTimer(callback, state, dueTime);
            return Timer;
        }

        public void Advance(TimeSpan duration) => Timer.Advance(duration);
    }

    private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
    {
        private TimeSpan _remaining = dueTime;
        private bool _elapsed;

        public bool WasDisposed { get; private set; }

        public void Advance(TimeSpan duration)
        {
            _remaining -= duration;
            if (!WasDisposed && !_elapsed && _remaining <= TimeSpan.Zero)
            {
                _elapsed = true;
                FireQueuedCallback();
            }
        }

        public void FireQueuedCallback() => callback(state);

        public bool Change(TimeSpan newDueTime, TimeSpan period) => throw new NotSupportedException();

        public void Dispose() => WasDisposed = true;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
