using System.IO.Pipes;
using CDPIUI.Shared.Pipe;
using CDPIUI.Shared.Pipe.Models;
using CDPIUI.TrayIcon.Helper.Basic;

namespace CDPIUI.TrayIcon.Tests;

public sealed class TrayPipeExitTests
{
    [Fact]
    public async Task ExitAdmitsOneRequestForTheTrayLifetime()
    {
        var trayExit = new TrayPipeExit();
        Assert.False(trayExit.IsRequested);
        Assert.True(trayExit.TryRequest());

        var pendingConnection = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var warnings = new List<string>();
        Task drain = TrayPipeExit.DrainAsync(_ => pendingConnection.Task,
            () => Task.CompletedTask, TimeSpan.FromSeconds(5), warnings.Add);
        Assert.True(trayExit.IsRequested);
        Assert.False(trayExit.TryRequest());
        Assert.False(drain.IsCompleted);

        pendingConnection.SetResult(true);
        await drain;
        Assert.True(trayExit.IsRequested);
        Assert.False(trayExit.TryRequest());
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task DrainWaitsForPeerCloseAfterReadingFinalPacketAndThenForListenerCleanup()
    {
        var timeout = TimeSpan.FromSeconds(5);
        using var deadline = new CancellationTokenSource(timeout);
        var pipeName = $"Cdpiui.Tray.Exit.{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 4096, 4096);
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(deadline.Token), client.ConnectAsync(deadline.Token));

        var fixture = new FixturePipeServer(server);
        Task<int> serverRead = server.ReadAsync(new byte[1], deadline.Token).AsTask();
        var stopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var warnings = new List<string>();

        Task drain = TrayPipeExit.DrainAsync(fixture.SendGuiCloseAndWaitAsync, () =>
        {
            stopStarted.SetResult();
            return cleanup.Task;
        }, timeout, warnings.Add);

        Assert.False(stopStarted.Task.IsCompleted);
        string packet = await new StreamString(client).ReadStringAsync(deadline.Token);
        var message = Assert.IsType<ApplicationMessageModel>(PipeModelConvertor.ConvertBack(packet));
        Assert.Equal(ApplicationMessageIds.CloseApplicationUI, message.MessageType);
        Assert.DoesNotContain("?", packet);
        Assert.False(stopStarted.Task.IsCompleted);

        client.Dispose();
        Assert.Equal(0, await serverRead);
        fixture.ObservePeerClose();
        await stopStarted.Task.WaitAsync(timeout);
        Assert.False(drain.IsCompleted);

        cleanup.SetResult();
        await drain.WaitAsync(timeout);
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task SetupCanOnlyAskAnIdleGuiToCloseAndMustRespectARefusal()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string name = $"Cdpiui.Tray.Upgrade.{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(deadline.Token), client.ConnectAsync(deadline.Token));
        var fixture = new FixturePipeServer(server);

        long start = Environment.TickCount64;
        var upgrade = ApplicationMessageModel.CreateUpgradeClose(start);
        Task<bool> request = fixture.AskIdleGuiToCloseAsync(upgrade, deadline.Token);
        string packet = await new StreamString(client).ReadStringAsync(deadline.Token);
        var message = Assert.IsType<ApplicationMessageModel>(PipeModelConvertor.ConvertBack(packet));
        Assert.Equal(ApplicationMessageIds.CloseIdleGuiForUpgrade, message.MessageType);
        Assert.True(message.IsCurrentUpgradeClose(start));
        Assert.False(message.IsCurrentUpgradeClose(start + 8000));
        Assert.False(request.IsCompleted);
        deadline.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        Assert.True(server.IsConnected);
    }

    [Fact]
    public async Task DrainDoesNotStopListenerWhenPeerRemainsConnected()
    {
        var pendingConnection = new TaskCompletionSource<bool>();
        var warnings = new List<string>();
        int stopRequests = 0;

        await TrayPipeExit.DrainAsync(_ => pendingConnection.Task, () =>
        {
            stopRequests++;
            return Task.CompletedTask;
        }, TimeSpan.Zero, warnings.Add);

        Assert.Equal(0, stopRequests);
        Assert.Single(warnings);
        Assert.Contains("GUI connection", warnings[0]);
    }

    [Fact]
    public async Task DrainDoesNotStopListenerAfterFailedGuiClose()
    {
        var warnings = new List<string>();
        await TrayPipeExit.DrainAsync(_ => Task.FromResult(false),
            () => throw new InvalidOperationException("The listener must remain running."),
            TimeSpan.FromSeconds(5), warnings.Add);

        Assert.Equal("Cannot confirm that the GUI connection closed during Tray exit.", Assert.Single(warnings));
    }

    private sealed class FixturePipeServer : PipeServer
    {
        public FixturePipeServer(PipeStream connection)
        {
            PipeStream = connection;
            StreamString = new StreamString(connection);
            Logger = null;
        }

        protected override bool CanSend(string message) => true;

        public void ObservePeerClose()
        {
            PipeStream = null;
            StreamString = null;
            NotifyDisconnected();
        }
    }
}
