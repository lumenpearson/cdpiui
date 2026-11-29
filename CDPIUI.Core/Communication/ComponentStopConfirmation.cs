using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace CDPIUI.Core.Communication;

internal readonly record struct ComponentStopResult(bool WasRunning);

internal sealed class ComponentStopConfirmation
{
    // A disconnected identity stays retired for as long as any caller can reuse it.
    private readonly ConditionalWeakTable<object, CancellationTokenSource> _connectionLifetimes = new();
    private readonly ConcurrentDictionary<string, PendingStop> _pending = new(StringComparer.Ordinal);

    internal async Task<ComponentStopResult?> ConfirmAsync(
        string componentId,
        object connection,
        Func<string, CancellationToken, Task<bool>> send,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, GetConnectionLifetime(connection).Token);

        CancellationToken token = budget.Token;
        string requestId = Guid.NewGuid().ToString("N");
        var pending = new PendingStop(componentId, connection, token);
        if (!_pending.TryAdd(requestId, pending))
            return null;

        try
        {
            token.ThrowIfCancellationRequested();
            if (!await send(requestId, token).WaitAsync(token).ConfigureAwait(false))
                return null;

            ComponentStopResult? result = await pending.Completion.Task.WaitAsync(token).ConfigureAwait(false);
            return token.IsCancellationRequested ? null : result;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            pending.Completion.TrySetResult(null);
            _pending.TryRemove(requestId, out _);
        }
    }

    internal bool TryComplete(string requestId, string componentId, object connection, ComponentStopResult? result) =>
        _pending.TryGetValue(requestId, out PendingStop? pending) &&
        string.Equals(componentId, pending.ComponentId, StringComparison.Ordinal) &&
        ReferenceEquals(connection, pending.Connection) &&
        !pending.Token.IsCancellationRequested &&
        pending.Completion.TrySetResult(result);

    internal void Disconnect(object connection) => GetConnectionLifetime(connection).Cancel();

    private CancellationTokenSource GetConnectionLifetime(object connection) =>
        _connectionLifetimes.GetValue(connection, static _ => new CancellationTokenSource());

    private sealed class PendingStop(string componentId, object connection, CancellationToken token)
    {
        public string ComponentId { get; } = componentId;
        public object Connection { get; } = connection;
        public CancellationToken Token { get; } = token;
        public TaskCompletionSource<ComponentStopResult?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
