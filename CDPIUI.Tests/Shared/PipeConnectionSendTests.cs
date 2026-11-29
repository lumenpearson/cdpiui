using System.IO.Pipes;
using CDPIUI.Shared.Pipe;

namespace CDPIUI.Tests.Shared;

public sealed class PipeConnectionSendTests
{
    [Fact]
    public async Task AScopedWriteUsesOnlyItsOriginalConnection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sender = new ScopedSender();
        using var previous = CreateServer();
        string pipeName = Guid.NewGuid().ToString("N");
        using var current = CreateServer(pipeName);
        using var receiver = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(current.WaitForConnectionAsync(timeout.Token), receiver.ConnectAsync(timeout.Token));

        sender.Bind(current);
        Assert.False(await sender.SendBoundAsync("previous reply", previous, timeout.Token));
        Assert.True(await sender.SendBoundAsync("current reply", current, timeout.Token));

        var reader = new StreamString(receiver);
        Assert.Equal("current reply", await reader.ReadStringAsync(timeout.Token));
    }

    private static NamedPipeServerStream CreateServer(string? name = null) =>
        new(name ?? Guid.NewGuid().ToString("N"), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

    private sealed class ScopedSender : PipeServiceBase
    {
        public void Bind(PipeStream connection)
        {
            PipeStream = connection;
            StreamString = new StreamString(connection);
        }

        public Task<bool> SendBoundAsync(string message, PipeStream connection, CancellationToken token) =>
            SendMessageOnConnectionAsync(message, connection, token);
    }
}
