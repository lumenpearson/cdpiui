using System.IO.Pipes;
using CDPIUI.Shared.Pipe;
using CDPIUI.Shared.Pipe.Models;
using CDPIUI.TrayIcon.Helper.Basic;

namespace CDPIUI.TrayIcon.Tests;

public sealed class TrayUpgradeExitTests
{
    // The test SDK can start dotnet through a directory junction.
    private static string ClientImage => Assert.IsType<string>(PipePeerVerifier.GetProcessImagePath((uint)Environment.ProcessId));

    [Theory]
    [InlineData(0, true)]
    [InlineData(8000, false)]
    public async Task TrayChecksDeadlineWhenTheUiCallbackRuns(int elapsed, bool expectedExit)
    {
        var request = ApplicationMessageModel.CreateUpgradeClose(Environment.TickCount64 - elapsed);
        int exits = 0;
        bool accepted = await TrayUpgradeExit.TryQueueExitAsync(callback => callback(), () => exits++,
            request, CancellationToken.None);
        Assert.Equal(expectedExit, accepted);
        Assert.Equal(expectedExit ? 1 : 0, exits);
    }

    [Fact]
    public async Task TimeoutReleasesTheListenerAndInvalidatesTheQueuedCallback()
    {
        using var timeout = new CancellationTokenSource();
        var request = ApplicationMessageModel.CreateUpgradeClose(Environment.TickCount64);
        int exits = 0;
        Action? queued = null;
        Task<bool> pending = TrayUpgradeExit.TryQueueExitAsync(callback => queued = callback, () => exits++,
            request, timeout.Token);
        timeout.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.NotNull(queued);
        queued();
        Assert.Equal(0, exits);
    }

    [Fact]
    public async Task OnlyAnExplicitRequestFromTheExpectedImageCompletesTheWait()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string name = $"CDPIUI.Upgrade.Test.{Guid.NewGuid():N}";
        Task listener = TrayUpgradeExit.WaitForRequestAsync(name, ClientImage, deadline.Token);

        using (var client = await ConnectAsync(name, deadline.Token))
            await client.WriteAsync(new byte[] { 0 }, deadline.Token);

        using var accepted = await ConnectAsync(name, deadline.Token);
        Assert.False(listener.IsCompleted);
        await accepted.WriteAsync(new byte[] { 1 }, deadline.Token);
        await listener.WaitAsync(deadline.Token);
    }

    [Fact]
    public async Task AClientOutsideTheSystemInstallerDirectoryCannotRequestExit()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string name = $"CDPIUI.Upgrade.Test.{Guid.NewGuid():N}";
        string other = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"),
            Path.GetFileName(Environment.ProcessPath!));
        Task listener = TrayUpgradeExit.WaitForRequestAsync(name, other, deadline.Token);

        using var rejected = await ConnectAsync(name, deadline.Token);
        try { await rejected.WriteAsync(new byte[] { 1 }, deadline.Token); }
        catch (IOException) { /* The server can close before the write. */ }
        using var replacement = await ConnectAsync(name, deadline.Token);
        Assert.False(listener.IsCompleted);
        deadline.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listener);
    }

    [Fact]
    public async Task AnIdleConnectionCannotBlockTheNextRequest()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string name = $"CDPIUI.Upgrade.Test.{Guid.NewGuid():N}";
        Task listener = TrayUpgradeExit.WaitForRequestAsync(name, ClientImage, deadline.Token);
        using var stalled = await ConnectAsync(name, deadline.Token);
        using var next = await ConnectAsync(name, deadline.Token);
        Assert.False(listener.IsCompleted);
        await next.WriteAsync(new byte[] { 1 }, deadline.Token);
        await listener.WaitAsync(deadline.Token);
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(string name, CancellationToken token)
    {
        var client = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.Asynchronous);
        try
        {
            await client.ConnectAsync(token);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}
