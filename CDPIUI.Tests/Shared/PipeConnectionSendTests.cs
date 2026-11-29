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
        CancellationToken token = timeout.Token;
        await Task.WhenAll(current.WaitForConnectionAsync(token), receiver.ConnectAsync(token)).WaitAsync(token);

        sender.Bind(current);
        var reader = new StreamString(receiver);
        Task<string> reply = reader.ReadStringAsync(token);
        Assert.False(await sender.SendBoundAsync("previous reply", previous, token).WaitAsync(token));
        Assert.True(await sender.SendBoundAsync("current reply", current, token).WaitAsync(token));
        Assert.Equal("current reply", await reply.WaitAsync(token));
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
