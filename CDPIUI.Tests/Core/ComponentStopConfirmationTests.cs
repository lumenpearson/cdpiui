using CDPIUI.Core.Communication;

namespace CDPIUI.Tests.Core;

public sealed class ComponentStopConfirmationTests
{
    private static readonly TimeSpan TestLimit = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ReplyMustMatchTheRequestComponentAndConnection()
    {
        var confirmation = new ComponentStopConfirmation();
        var connection = new Connection("tray");
        var otherConnection = new Connection("tray");
        var sendFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string requestId = "";
        Task<ComponentStopResult?> pending = confirmation.ConfirmAsync(
            "Component", connection, (id, _) =>
            {
                requestId = id;
                return sendFinished.Task;
            }, CancellationToken.None);

        var stopped = new ComponentStopResult(true);
        Assert.NotEmpty(requestId);
        Assert.False(confirmation.TryComplete("old-request", "Component", connection, stopped));
        Assert.False(confirmation.TryComplete(requestId, "component", connection, stopped));
        Assert.False(confirmation.TryComplete(requestId, "Component", otherConnection, stopped));
        Assert.True(confirmation.TryComplete(requestId, "Component", connection, stopped));
        Assert.False(pending.IsCompleted);

        sendFinished.SetResult(true);
        Assert.Equal(stopped, await pending.WaitAsync(TestLimit));
        Assert.False(confirmation.TryComplete(requestId, "Component", connection, stopped));
    }

    [Fact]
    public async Task ANewRequestForTheSameComponentRejectsThePreviousReply()
    {
        var confirmation = new ComponentStopConfirmation();
        var connection = new Connection("tray");
        string oldRequestId = "";
        Assert.Null(await confirmation.ConfirmAsync("Component", connection, (id, _) =>
        {
            oldRequestId = id;
            return Task.FromResult(false);
        }, CancellationToken.None).WaitAsync(TestLimit));

        string currentRequestId = "";
        Task<ComponentStopResult?> pending = confirmation.ConfirmAsync("Component", connection, (id, _) =>
        {
            currentRequestId = id;
            return Task.FromResult(true);
        }, CancellationToken.None);

        var alreadyStopped = new ComponentStopResult(false);
        Assert.NotEqual(oldRequestId, currentRequestId);
        Assert.False(confirmation.TryComplete(oldRequestId, "Component", connection, alreadyStopped));
        Assert.True(confirmation.TryComplete(currentRequestId, "Component", connection, alreadyStopped));
        Assert.Equal(alreadyStopped, await pending.WaitAsync(TestLimit));
    }

    [Fact]
    public async Task NegativeReplyCompletesWithoutPermission()
    {
        var confirmation = new ComponentStopConfirmation();
        var connection = new Connection("tray");
        string requestId = "";
        Task<ComponentStopResult?> pending = confirmation.ConfirmAsync("Component", connection, (id, _) =>
        {
            requestId = id;
            return Task.FromResult(true);
        }, CancellationToken.None);

        Assert.True(confirmation.TryComplete(requestId, "Component", connection, null));
        Assert.Null(await pending.WaitAsync(TestLimit));
        Assert.False(confirmation.TryComplete(requestId, "Component", connection, new ComponentStopResult(true)));
    }

    [Fact]
    public async Task DisconnectCancelsPendingSendAndRetiresOnlyItsConnection()
    {
        var confirmation = new ComponentStopConfirmation();
        var connection = new Connection("tray");
        var replacement = new Connection("tray");
        var sendFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string disconnectedRequestId = "";
        CancellationToken sendToken = default;
        Task<ComponentStopResult?> disconnected = confirmation.ConfirmAsync(
            "Component", connection, (id, token) =>
            {
                disconnectedRequestId = id;
                sendToken = token;
                return sendFinished.Task;
            }, CancellationToken.None);

        string replacementRequestId = "";
        Task<ComponentStopResult?> live = confirmation.ConfirmAsync("Component", replacement, (id, _) =>
        {
            replacementRequestId = id;
            return Task.FromResult(true);
        }, CancellationToken.None);

        confirmation.Disconnect(connection);
        Assert.Null(await disconnected.WaitAsync(TestLimit));
        Assert.True(sendToken.IsCancellationRequested);
        Assert.False(confirmation.TryComplete(disconnectedRequestId, "Component", connection, new ComponentStopResult(true)));
        Assert.Null(await confirmation.ConfirmAsync(
            "Component", connection, (_, _) => throw new InvalidOperationException("Unexpected send on disconnected session."),
            CancellationToken.None).WaitAsync(TestLimit));

        var stopped = new ComponentStopResult(true);
        Assert.True(confirmation.TryComplete(replacementRequestId, "Component", replacement, stopped));
        Assert.Equal(stopped, await live.WaitAsync(TestLimit));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationClearsTheRequestDuringSendOrReply(bool sendCompleted)
    {
        var confirmation = new ComponentStopConfirmation();
        var connection = new Connection("tray");
        using var cancellation = new CancellationTokenSource();
        var blockedSend = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string requestId = "";
        Task<ComponentStopResult?> pending = confirmation.ConfirmAsync("Component", connection, (id, _) =>
        {
            requestId = id;
            return sendCompleted ? Task.FromResult(true) : blockedSend.Task;
        }, cancellation.Token);

        Assert.NotEmpty(requestId);
        cancellation.Cancel();

        Assert.Null(await pending.WaitAsync(TestLimit));
        Assert.False(confirmation.TryComplete(requestId, "Component", connection, new ComponentStopResult(true)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimeoutCoversSendOrReply(bool sendCompleted)
    {
        var confirmation = new ComponentStopConfirmation();
        var connection = new Connection("tray");
        using var timeout = new CancellationTokenSource();
        var blockedSend = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ComponentStopResult?> pending = confirmation.ConfirmAsync(
            "Component", connection, (_, _) => sendCompleted ? Task.FromResult(true) : blockedSend.Task, timeout.Token);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(50));

        Assert.Null(await pending.WaitAsync(TestLimit));
    }

    private sealed record Connection(string Name);
}
