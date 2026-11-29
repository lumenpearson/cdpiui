using CDPIUI.TrayIcon.Helper.Basic;

namespace CDPIUI.TrayIcon.Tests;

public sealed class PipeConnectionCleanupTests
{
    [Fact]
    public void ClosesTheStreamBeforeNotifying()
    {
        var observed = new List<string>();
        var pipe = new CleanupFixture(() => observed.Add("close"));

        PipeConnectionCleanup.Complete(pipe, () => observed.Add("detach"), () => observed.Add("notify"), observed.Add);

        Assert.Equal(new[] { "detach", "close", "notify" }, observed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClosingAnEndedConnectionStillNotifies(bool alreadyClosed)
    {
        var warnings = new List<string>();
        bool notified = false;
        var pipe = new CleanupFixture(() =>
        {
            if (alreadyClosed)
                throw new InvalidOperationException("Already closed");
            throw new IOException("Connection ended");
        });

        PipeConnectionCleanup.Complete(pipe, null, () => notified = true, warnings.Add);

        Assert.True(notified);
        Assert.StartsWith("Cannot close the pipe connection:", Assert.Single(warnings));
    }

    [Fact]
    public void ARepeatedDisconnectStillClosesTheStreamAndNotifies()
    {
        var observed = new List<string>();
        var warnings = new List<string>();
        var pipe = new CleanupFixture(() => observed.Add("close"));

        PipeConnectionCleanup.Complete(pipe, () => throw new InvalidOperationException("Already disconnected"),
            () => observed.Add("notify"), warnings.Add);

        Assert.Equal(new[] { "close", "notify" }, observed);
        Assert.StartsWith("Cannot disconnect the pipe client:", Assert.Single(warnings));
    }

    [Fact]
    public void ANotificationFailureDoesNotInterruptLaterCleanup()
    {
        var warnings = new List<string>();
        int closed = 0;
        int notified = 0;

        PipeConnectionCleanup.Complete(new CleanupFixture(() => closed++), null,
            () => throw new InvalidOperationException("Subscriber could not complete"), warnings.Add);
        PipeConnectionCleanup.Complete(new CleanupFixture(() => closed++), null,
            () => notified++, warnings.Add);

        Assert.Equal(2, closed);
        Assert.Equal(1, notified);
        Assert.StartsWith("Disconnect notification failed:", Assert.Single(warnings));
    }

    private sealed class CleanupFixture(Action close) : IDisposable
    {
        public void Dispose() => close();
    }
}
