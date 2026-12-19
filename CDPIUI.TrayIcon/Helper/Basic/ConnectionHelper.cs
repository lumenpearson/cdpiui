using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;
using CDPIUI.Shared.Pipe;
using CDPIUI.Shared.Pipe.Models;

namespace CDPIUI.TrayIcon.Helper.Basic;

public class PipeServer : PipeServiceBase
{
    private int _maxServerInstances = 1;
    private readonly object _listenerLifetime = new();
    private Task? _listenerTask;
    private Task? _stopTask;

    private volatile PipeAuthorizationDeadline? _connectionAuthorization;

    // New at each start. The GUI finds the pipe only through the session file.
    private string _pipeName = PipeSession.CreatePipeName();
    private bool _isPipeNamePublished;

    private static PipeServer? _instance;
    private static readonly object SyncRoot = new object();

    public static PipeServer Instance
    {
        get
        {
            lock (SyncRoot)
            {
                _instance ??= new PipeServer();
                return _instance;
            }
        }
    }

    public PipeServer()
    {
        Logger = Basic.Logger.Instance;
    }

    public void Init() { }

    public void Start()
    {
        lock (_listenerLifetime)
        {
            if (_listenerTask != null)
                throw new InvalidOperationException("Server already started");

            CreateCancellationToken();
            CancellationToken stopToken = CancellationToken.GetValueOrDefault();
            _stopTask = null;
            _listenerTask = Task.Run(() => ListenLoopAsync(stopToken));
        }
    }

    private async Task ListenLoopAsync(CancellationToken stopToken)
    {
        while (!stopToken.IsCancellationRequested)
        {
            try
            {
                var ps = PipeAccessPolicy.CreatePipeSecurity();

                // FirstPipeInstance: if a pipe with this name exists, the creation fails. Thus the
                // tray never adds an instance to a pipe that another program created.
                PipeStream = NamedPipeServerStreamAcl.Create(
                    _pipeName,
                    PipeDirection.InOut,
                    _maxServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
                    inBufferSize: 0,
                    outBufferSize: 0,
                    pipeSecurity: ps);

                // Published only after the pipe exists, so no other program can create a pipe
                // with this name first.
                if (!_isPipeNamePublished)
                {
                    PipeSessionWriter.Publish(_pipeName);
                    _isPipeNamePublished = true;
                }
            }
            catch (Exception ex)
            {
                PipeStream?.Dispose();
                PipeStream = null;

                // The desktop user can read the published name. Thus a program of that user can
                // create a pipe with it while the tray creates the next instance. A new name is
                // unknown to that program until the tray has created the pipe and published it.
                _pipeName = PipeSession.CreatePipeName();
                _isPipeNamePublished = false;
                Logger?.CreateWarningLog(nameof(PipeServer), $"Cannot create or publish the pipe, retrying with a new name: {ex.Message}");
                try
                { await Task.Delay(TimeSpan.FromSeconds(2), stopToken); }
                catch (OperationCanceledException) when (stopToken.IsCancellationRequested) { break; }
                continue;
            }

            try
            {
                await ((NamedPipeServerStream)PipeStream).WaitForConnectionAsync(stopToken);

                int threadId = Thread.CurrentThread.ManagedThreadId;
                if (!PipePeerVerifier.IsClientExpected((NamedPipeServerStream)PipeStream, PipeAccessPolicy.ExpectedClientPath))
                {
                    Logger?.CreateWarningLog(nameof(PipeServer), "Rejected a pipe client that is not the application UI.");
                    continue;
                }

                Logger?.CreateDebugLog(nameof(PipeServer), $"Client connected on thread[{threadId}].");
                var connectedStream = (NamedPipeServerStream)PipeStream;
                var authorization = new PipeAuthorizationDeadline();
                _connectionAuthorization = authorization;
                await authorization.RunAsync(HandleConnectionAsync,
                    () => DisconnectClient(connectedStream, "The client did not authorize in time; disconnecting."),
                    AuthorizationTimeout, TimeProvider.System);
            }
            catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
            {
                break;
            }
            catch (IOException ex)
            {
                Logger?.CreateErrorLog(nameof(PipeServer), $"Pipe accept or communication error: {ex.Message}");
            }
            catch (Exception ex)
            {
                Logger?.CreateErrorLog(nameof(PipeServer), $"Pipe failure: {ex.Message}");
            }
            finally
            {
                _connectionAuthorization = null;
                PipeStream? finishedStream = PipeStream;
                PipeStream = null;
                StreamString = null;

                PipeConnectionCleanup.Complete(finishedStream, () =>
                {
                    if (finishedStream is NamedPipeServerStream server && server.IsConnected)
                        server.Disconnect();
                }, NotifyDisconnected, warning => Logger?.CreateWarningLog(nameof(PipeServer), warning));

                Logger?.CreateDebugLog(nameof(PipeServer), $"Client handler finished.");
            }
        }
    }

    private static readonly TimeSpan AuthorizationTimeout = TimeSpan.FromSeconds(15);

    private void DisconnectClient(NamedPipeServerStream connection, string reason)
    {
        if (!connection.IsConnected)
            return;

        Logger?.CreateWarningLog(nameof(PipeServer), reason);
        try
        { connection.Disconnect(); }
        catch (Exception ex)
        {
            // The client can leave at the same time; the pipe is then already closed.
            Logger?.CreateDebugLog(nameof(PipeServer), $"Cannot disconnect the client: {ex.Message}");
        }
    }

    // Before authorization only service messages (connection, authorization result) go out:
    // component output and paths are for the authorized GUI only.
    protected override bool CanSend(string message)
    {
        if (_connectionAuthorization?.IsAuthorized == true)
            return true;
        try
        {
            return PipeModelConvertor.ConvertBack(message) is ServiceMessageModel;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Compared in constant time, so the time of a wrong answer tells nothing about the secret.
    private static bool SecretEquals(string? value, string secret) =>
        value != null && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(value), System.Text.Encoding.UTF8.GetBytes(secret));

    protected override async Task RunMessageActions(IPipeMessage message)
    {
        PipeAuthorizationDeadline? authorization = _connectionAuthorization;
        if (message is ServiceMessageModel { MessageType: ServiceMessageIds.RequestAuth } messageModel)
        {
            if (authorization == null || PipeStream is not NamedPipeServerStream requestingConnection)
                return;

            // An empty key must never let a client in.
            string key = PipeSessionWriter.Key;
            if (!string.IsNullOrEmpty(key) &&
                messageModel.MessageData != null && SecretEquals(messageModel.MessageData["GUID"], key))
            {
                if (!authorization.TryAuthorize())
                    return;

                _ = SendMessageOnConnectionAsync(ServiceMessageModel.AuthSuccessful().ToString(), requestingConnection);
            }
            else
            {
                authorization.RevokeAuthorization();
                await SendMessageOnConnectionAsync(ServiceMessageModel.AuthFailure().ToString(), requestingConnection);
                DisconnectClient(requestingConnection, "Authorization failed; disconnecting the client.");
                return;
            }
        }

        if (authorization?.IsAuthorized != true)
        {
            Logger?.CreateWarningLog(nameof(PipeServer), "Authorization failed.");
            return;
        }

        if (message is CONPTYMessageModel { MessageType: CONPTYMessageIds.StopForFileChange } request &&
            PipeStream is PipeStream connection)
        {
            await CommandsHandler.ConfirmStopForFileChangeAsync(request,
                () => ReferenceEquals(PipeStream, connection) && authorization.IsAuthorized && connection.IsConnected,
                response => SendMessageOnConnectionAsync(response.ToString(), connection));
            return;
        }

        await CommandsHandler.HandleCommandAsync(message);
    }

    internal Task<bool> SendGuiCloseAndWaitAsync(CancellationToken deadline) =>
        SendGuiCloseAndWaitAsync(new ApplicationMessageModel { MessageType = ApplicationMessageIds.CloseApplicationUI }, deadline);

    internal Task<bool> AskIdleGuiToCloseAsync(ApplicationMessageModel request, CancellationToken deadline) =>
        request.IsCurrentUpgradeClose(Environment.TickCount64)
            ? SendGuiCloseAndWaitAsync(request, deadline)
            : Task.FromResult(false);

    private async Task<bool> SendGuiCloseAndWaitAsync(ApplicationMessageModel message, CancellationToken deadline)
    {
        if (PipeStream is not { IsConnected: true } connection)
            return true;

        var peerClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void ObserveDisconnect()
        {
            if (!ReferenceEquals(PipeStream, connection))
                peerClosed.TrySetResult();
        }

        Disconnected += ObserveDisconnect;
        try
        {
            // The listener can finish between capturing the connection and subscribing.
            ObserveDisconnect();
            if (peerClosed.Task.IsCompleted)
                return true;

            if (!await SendMessageOnConnectionAsync(message.ToString(), connection, deadline).WaitAsync(deadline))
                return peerClosed.Task.IsCompleted;

            // The existing GUI closes its connection when it handles this command.
            await peerClosed.Task.WaitAsync(deadline);
            return true;
        }
        finally
        {
            Disconnected -= ObserveDisconnect;
        }
    }

    // A disconnect callback runs on the listener and can request stop without joining itself.
    public override void Dispose() => _ = StopAsync();

    internal Task StopAsync()
    {
        lock (_listenerLifetime)
        {
            if (_stopTask != null)
                return _stopTask;
            if (_listenerTask is not { } listener || CancellationTokenSource is not { } stopSource)
                return Task.CompletedTask;

            _stopTask = Task.Run(() => StopListenerAsync(listener, stopSource));
            return _stopTask;
        }
    }

    private async Task StopListenerAsync(Task listener, CancellationTokenSource stopSource)
    {
        try
        {
            try
            {
                stopSource.Cancel();
            }
            finally
            {
                // The listener closes its connection and notifies subscribers before it returns.
                await listener.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopSource.IsCancellationRequested)
        {
            // The listener stopped in response to the session cancellation.
        }
        catch (Exception ex)
        {
            Logger?.CreateErrorLog(nameof(PipeServer), $"Pipe server stop failed: {ex}");
        }
        finally
        {
            lock (_listenerLifetime)
            {
                stopSource.Dispose();
                CancellationTokenSource = null;
                CancellationToken = null;
                _listenerTask = null;
            }
        }
    }

}



public class ScriptHelper
{
    public static string[] GetArgsFromString(string scriptString)
    {
        Match match = Regex.Match(scriptString, @"\((.*?)\)$", RegexOptions.Singleline);
        if (match.Success)
        {
            return match.Groups[1].Value.Split("$SEPARATOR");
        }
        return [scriptString];
    }
}
