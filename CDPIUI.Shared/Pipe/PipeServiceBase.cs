using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using CDPIUI.Shared.Logger;
using CDPIUI.Shared.Pipe.Models;

namespace CDPIUI.Shared.Pipe;

public class PipeServiceBase : IDisposable
{
    protected PipeStream? PipeStream;
    protected StreamString? StreamString;

    protected CancellationTokenSource? CancellationTokenSource;
    protected CancellationToken? CancellationToken;

    protected ILogger? Logger;

    public event Action? Connected;
    public event Action? Disconnected;

    public bool IsConnected => PipeStream?.IsConnected ?? false;

    protected void CreateCancellationToken()
    {
        CancellationTokenSource = new CancellationTokenSource();
        CancellationToken = CancellationTokenSource.Token;
    }

    protected PipeServiceBase()
    {

    }

    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public async Task HandleConnectionAsync()
    {
        if (PipeStream is not { } connection)
            return;

        var stream = new StreamString(connection);
        StreamString = stream;
        CancellationToken? stopToken = CancellationToken;

        _ = SendConnectionPacket();

        while (connection.IsConnected && stopToken is { IsCancellationRequested: false } token)
        {
            string message;
            try
            {
                message = await stream.ReadStringAsync(token);
            }
            catch (EndOfStreamException)
            {
                break;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (InvalidDataException)
            {
                // Close this connection before caller cleanup can wait for pending writes.
                connection.Dispose();
                Logger?.CreateWarningLog(nameof(PipeServiceBase), "Rejected a pipe frame. Closing the connection.");
                break;
            }

            if (token.IsCancellationRequested)
                break;

            if (string.IsNullOrEmpty(message))
                continue;

            // Not awaited: a handler can run for minutes. It runs on this thread up to its
            // first await, so a handler can keep the order of arrival there.
            _ = RunStringMessageActions(message);
            Logger?.CreateDebugLog(nameof(PipeServiceBase), $"Received message: {RedactSecrets(message)}");
        }
        Logger?.CreateInfoLog(nameof(PipeServiceBase), $"{stopToken?.IsCancellationRequested}, {connection.IsConnected.ToString()}");
    }

    // The authentication GUID must not end up in log files.
    private static string RedactSecrets(string message) =>
        System.Text.RegularExpressions.Regex.Replace(message, "(GUID=)[^&]*", "$1***",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // Catches and logs its own errors, so a caller can start it without waiting for it.
    public async Task SendMessage(string message)
    {
        try
        {
            await SendMessageAsync(message);
        }
        catch (Exception ex)
        {
            Logger?.CreateWarningLog(nameof(PipeServiceBase), $"Cannot send a message: {ex.Message}");
        }
    }
    public async Task<bool> SendMessageAsync(string message)
    {
        return await SendStringMessageToPipe(message);
    }

    protected Task<bool> SendMessageOnConnectionAsync(string message, PipeStream connection, CancellationToken waitToken = default) =>
        SendStringMessageToPipe(message, connection, waitToken);

    /// <summary>
    /// Lets a server hold messages back, for example until the client is authorized.
    /// </summary>
    protected virtual bool CanSend(string message) => true;

    protected virtual async Task SendConnectionPacket()
    {
        if (PipeStream == null)
            return;

        await SendMessageAsync(ServiceMessageModel.ConnectionSuccessful().ToString());
    }

    // Catches and logs its own errors; the read loop does not wait for it.
    private async Task RunStringMessageActions(string message)
    {
        try
        {
            var model = PipeModelConvertor.ConvertBack(message);
            if (model != null)
                await RunMessageActions(model);
        }
        catch (Exception ex)
        {
            Logger?.CreateWarningLog(nameof(PipeServiceBase), "Exception " + ex.Message);
        }
    }

    protected virtual async Task RunMessageActions(IPipeMessage model)
    {
        if (model is ServiceMessageModel serviceMessageModel &&
            serviceMessageModel.MessageType == ServiceMessageIds.AuthOK)
        {
            Connected?.Invoke();
        }

        await Task.CompletedTask;
    }

    private async Task<bool> SendStringMessageToPipe(
        string message, PipeStream? expectedConnection = null, CancellationToken waitToken = default)
    {
        Logger?.CreateDebugLog(nameof(PipeServiceBase), $"Message \"{RedactSecrets(message)}\" added to send queue");

        await _sendLock.WaitAsync(waitToken);

        try
        {
            if (waitToken.IsCancellationRequested)
                return false;

            // Checked under the lock: the client can change while the message waits, and the
            // listener clears the streams when the client leaves.
            if (!CanSend(message))
                return false;

            var pipeStream = PipeStream;
            var streamString = StreamString;
            if (pipeStream == null || !pipeStream.IsConnected || streamString == null)
            {
                Logger?.CreateInfoLog(nameof(PipeServiceBase), "Cannot send any message. Connect PIPE first!");
                return false;
            }

            if (expectedConnection != null &&
                (!ReferenceEquals(expectedConnection, pipeStream) || !streamString.IsFor(expectedConnection)))
                return false;

            // Finish a frame once its write begins. Cancellation applies only to admission.
            await streamString.WriteStringAsync(message, default);
            return true;
        }
        catch (Exception ex)
        {
            Logger?.CreateWarningLog(nameof(PipeServiceBase), $"Message \"{RedactSecrets(message)}\" cannot be sent: {ex.Message}");
            return false;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    protected void NotifyConnected() => Connected?.Invoke();
    protected void NotifyDisconnected() => Disconnected?.Invoke();

    public virtual void Dispose()
    {
        Disconnected?.Invoke();
        try
        {
            if (PipeStream?.IsConnected == true)
                PipeStream.WaitForPipeDrain();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The other side has already closed the pipe; there is nothing left to drain.
        }
        PipeStream?.Dispose();
        StreamString = null;

        if (CancellationTokenSource != null)
        {
            CancellationTokenSource.Cancel();
            CancellationTokenSource.Dispose();
            CancellationTokenSource = null;
            CancellationToken = null;
        }
    }
}
