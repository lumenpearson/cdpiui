using System.IO.Pipes;
using CDPIUI.Shared.Pipe;
using CDPIUI.Shared.Pipe.Models;

namespace CDPIUI.Tests.Shared;

public sealed class PipeConnectionReceiveTests
{
    [Fact]
    public async Task ReaderRejectionEndsTheReceiveLoopWithoutDispatch()
    {
        using var rejected = new RejectingReceivePipe();
        var receiver = new RecordingReceiver(rejected);

        await receiver.HandleConnectionAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(receiver.Messages);
        Assert.Equal(1, rejected.ReadAttempts);
        Assert.True(rejected.WasDisposed);
        Assert.False(rejected.IsConnected);
    }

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

    [Fact]
    public async Task ExplicitCancellationCompletesAPendingReceive()
    {
        var timeout = TimeSpan.FromSeconds(5);
        using var setupDeadline = new CancellationTokenSource(timeout);
        using var stop = new CancellationTokenSource();
        CancellationToken setupToken = setupDeadline.Token;
        string pipeName = Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(setupToken), client.ConnectAsync(setupToken)).WaitAsync(setupToken);

        using var observed = new ObservedReceivePipe(server);
        var receiver = new RecordingReceiver(observed, stop.Token, observed.ObserveNextRead);
        Task receive = receiver.HandleConnectionAsync();
        try
        {
            var message = ServiceMessageModel.ConnectionSuccessful();
            await new StreamString(client).WriteStringAsync(message.ToString(), setupToken).WaitAsync(setupToken);
            Task<int> pendingRead = await observed.NextRead.WaitAsync(setupToken);
            Assert.False(pendingRead.IsCompleted);
            var received = Assert.IsType<ServiceMessageModel>(Assert.Single(receiver.Messages));
            Assert.Equal(ServiceMessageIds.ConnectOK, received.MessageType);

            stop.Cancel();
            await receive.WaitAsync(timeout);
        }
        finally
        {
            client.Dispose();
            if (!receive.IsCompleted)
                await receive.WaitAsync(timeout);
        }
    }

    private sealed class RejectingReceivePipe : PipeStream
    {
        public RejectingReceivePipe() : base(PipeDirection.In, 0) => IsConnected = true;

        public int ReadAttempts { get; private set; }
        public bool WasDisposed { get; private set; }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ReadAttempts++;
            if (ReadAttempts > 1)
                throw new InvalidOperationException("The reader must stop after rejection.");

            return Task.FromException<int>(new InvalidDataException());
        }

        protected override void Dispose(bool disposing)
        {
            WasDisposed = disposing;
            base.Dispose(disposing);
        }
    }

    // Observe the next real read after dispatch, when cancellation cannot skip a pending read.
    private sealed class ObservedReceivePipe : PipeStream
    {
        private readonly NamedPipeServerStream _pipe;
        private readonly TaskCompletionSource<Task<int>> _nextRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _observeNextRead;

        public ObservedReceivePipe(NamedPipeServerStream pipe) : base(PipeDirection.In, 0)
        {
            _pipe = pipe;
            IsConnected = pipe.IsConnected;
        }

        public Task<Task<int>> NextRead => _nextRead.Task;

        public void ObserveNextRead() => _observeNextRead = true;

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Task<int> read = _pipe.ReadAsync(buffer, offset, count, cancellationToken);
            if (_observeNextRead)
                _nextRead.TrySetResult(read);
            return read;
        }
    }

    private sealed class RecordingReceiver : PipeServiceBase
    {
        private readonly TaskCompletionSource _messageReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Action? _onMessageReceived;

        public RecordingReceiver(PipeStream connection, CancellationToken cancellationToken = default, Action? onMessageReceived = null)
        {
            PipeStream = connection;
            CancellationToken = cancellationToken;
            _onMessageReceived = onMessageReceived;
        }

        public List<IPipeMessage> Messages { get; } = [];
        public Task MessageReceived => _messageReceived.Task;

        protected override Task SendConnectionPacket() => Task.CompletedTask;

        protected override Task RunMessageActions(IPipeMessage model)
        {
            Messages.Add(model);
            _onMessageReceived?.Invoke();
            _messageReceived.TrySetResult();
            return Task.CompletedTask;
        }
    }
}
