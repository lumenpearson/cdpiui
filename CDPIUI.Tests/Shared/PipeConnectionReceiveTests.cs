using System.IO.Pipes;
using CDPIUI.Shared.Pipe;
using CDPIUI.Shared.Pipe.Models;

namespace CDPIUI.Tests.Shared;

public sealed class PipeConnectionReceiveTests
{
    [Fact]
    public async Task DispatchesOneMessageAndCompletesWhenThePeerCloses()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        CancellationToken token = timeout.Token;
        string pipeName = Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var receiver = new RecordingReceiver(server);
        var message = ServiceMessageModel.ConnectionSuccessful();

        Task receive;
        using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.Asynchronous))
        {
            await Task.WhenAll(server.WaitForConnectionAsync(token), client.ConnectAsync(token)).WaitAsync(token);
            receive = receiver.HandleConnectionAsync();

            await new StreamString(client).WriteStringAsync(message.ToString(), token).WaitAsync(token);
            await receiver.MessageReceived.WaitAsync(token);
            Assert.False(receive.IsCompleted);
        }

        await receive.WaitAsync(token);
        var received = Assert.IsType<ServiceMessageModel>(Assert.Single(receiver.Messages));
        Assert.Equal(message.MessageType, received.MessageType);
    }

    private sealed class RecordingReceiver : PipeServiceBase
    {
        private readonly TaskCompletionSource _messageReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RecordingReceiver(PipeStream connection)
        {
            PipeStream = connection;
            CancellationToken = System.Threading.CancellationToken.None;
        }

        public List<IPipeMessage> Messages { get; } = [];
        public Task MessageReceived => _messageReceived.Task;

        protected override Task SendConnectionPacket() => Task.CompletedTask;

        protected override Task RunMessageActions(IPipeMessage model)
        {
            Messages.Add(model);
            _messageReceived.TrySetResult();
            return Task.CompletedTask;
        }
    }
}
