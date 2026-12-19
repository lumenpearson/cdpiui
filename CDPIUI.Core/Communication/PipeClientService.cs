using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading;
using CDPIUI.Core.ComponentServices;
using CDPIUI.Shared.Migration;
using CDPIUI.Shared.Pipe;
using CDPIUI.Shared.Pipe.Models;
using CDPIUI.Shared.PrettyErrorConversionService;
using CDPIUI.Shared.Security;

namespace CDPIUI.Core.Communication;

public class PipeClientService : PipeServiceBase
{
    private static PipeClientService? _instance;
    private static readonly object SyncRoot = new object();

    public static PipeClientService Instance
    {
        get
        {
            lock (SyncRoot)
            {
                _instance ??= new PipeClientService();
                return _instance;
            }
        }
    }

    public event Action<IPipeMessage>? MessageReceived;

    private bool _isInitialized;

    // The key of the tray start that published the pipe name of this connection.
    private string _sessionKey = string.Empty;

    private static readonly TimeSpan FileChangeStopTimeout = TimeSpan.FromSeconds(20);
    private readonly ComponentStopConfirmation _componentStops = new();
    private PipeStream? _fileChangeConnection;

    private PipeClientService()
    {
        SettingsManager.Instance.EnumPropertyChanged += SettingsManager_EnumPropertyChanged;

        Logger = Basic.Logger.Instance;
    }

    private void SettingsManager_EnumPropertyChanged(IEnumerable<string> _enum)
    {
        if (_enum.Count() >= 2)
        {
            if (_enum.ElementAt(0) == "CONFIGS")
            {
                _ = PipeHelper.SendConPTYPacket(CONPTYMessageIds.ProcessIdStartupArgsChanged, _enum.ElementAt(1));
                _ = ComponentTasksManager.Instance.SendTaskData(_enum.ElementAt(1));
            }
        }
    }

    // The tray makes a new pipe name at each start, so the pipe stream is made when the GUI connects.
    public void Init()
    {
        _isInitialized = true;
    }

    // Catches and logs its own errors after the check below, so a caller can start it without waiting for it.
    public Task Start()
    {
        if (!_isInitialized)
        {
            throw new InvalidOperationException("Call PipeClientService.Instance.Init first.");
        }
        return StartConnectionAsync();
    }

    private async Task StartConnectionAsync()
    {
        try
        {
            await ConnectToTrayAsync();

            if (PipeStream is not NamedPipeClientStream pipeStream || !pipeStream.IsConnected)
            {
                StartTrayProcess();
                Process.GetCurrentProcess().Kill();
                return;
            }

            if (!PipePeerVerifier.IsServerExpected(pipeStream, Path.Combine(Data.Directories.CurrentDirectory, "CDPIUI_TrayIcon.exe")))
            {
                Logger?.CreateErrorLog(nameof(PipeClientService), "Pipe server is not the application tray process. Connection closed.");
                Dispose();
                Process.GetCurrentProcess().Kill();
                return;
            }

            CancellationTokenSource.Dispose();
            CancellationTokenSource = null;
            CreateCancellationToken();

            await RunConnectionUntilClosedAsync();
        }
        catch (Exception ex)
        {
            Logger?.CreateErrorLog(nameof(PipeClientService), $"Cannot start the pipe client: {ex}");
        }
    }

    private async Task ConnectToTrayAsync()
    {
        CreateCancellationToken();

        CancellationTokenSource.CancelAfter(2000);
        try
        {
            await ConnectToPublishedPipeAsync(Timeout.InfiniteTimeSpan, CancellationToken ?? default);
        }
        catch (OperationCanceledException)
        {
            // Expected when the tray does not run yet; the checks below start it.
        }
        catch (Exception ex)
        {
            Logger?.CreateWarningLog(nameof(PipeClientService), $"Cannot connect to the tray: {ex.Message}");
        }

        if (!IsConnected && IsTrayProcessRunning())
        {
            try
            {
                await ConnectToPublishedPipeAsync(TimeSpan.FromMilliseconds(TrayStartupWaitMs), default);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException)
            {
                Logger?.CreateErrorLog(nameof(PipeClientService), $"Tray process is running but did not accept the connection: {ex.Message}");
            }
        }
    }

    // The tray publishes a new pipe name at each start, and only after it has created the pipe.
    // Thus the name and the key are read again for each attempt: a tray that starts in the
    // meantime is found, and a name that a program took after its tray ended is left.
    private async Task ConnectToPublishedPipeAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        string? failedPipeName = null;
        while (true)
        {
            TimeSpan attempt = SessionReadInterval;
            if (timeout != Timeout.InfiniteTimeSpan)
            {
                TimeSpan remaining = timeout - stopwatch.Elapsed;
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException("The tray did not accept the connection in time.");
                if (remaining < attempt)
                    attempt = remaining;
            }

            PipeSession? session = PipeSessionFile.TryRead(AppContext.BaseDirectory);
            if (session == null)
            {
                await Task.Delay(attempt, cancellationToken);
                continue;
            }

            var pipeStream = new NamedPipeClientStream(".", session.PipeName,
                PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            try
            {
                await pipeStream.ConnectAsync((int)Math.Ceiling(attempt.TotalMilliseconds), cancellationToken);
                _sessionKey = session.Key;
                PipeStream = pipeStream;
                return;
            }
            catch (TimeoutException)
            {
                pipeStream.Dispose();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                pipeStream.Dispose();
                // Once for each name. The name is not logged: only the desktop user may know it.
                if (failedPipeName != session.PipeName)
                {
                    Logger?.CreateWarningLog(nameof(PipeClientService), $"Cannot connect to the published pipe: {ex.Message}");
                    failedPipeName = session.PipeName;
                }
                await Task.Delay(attempt, cancellationToken);
            }
            catch
            {
                pipeStream.Dispose();
                throw;
            }
        }
    }

    private void StartTrayProcess()
    {
        RequestTrayStart(() => Data.Directories.CurrentDirectory, PrivilegedPathTrust.IsProtectedApplicationDirectory,
            StartElevatedTray, message => Logger?.CreateErrorLog(nameof(PipeClientService), message));
    }

    internal static void RequestTrayStart(Func<string> getDirectory, Func<string, string?[], bool> isProtectedPath,
        Action<string> launch, Action<string> reportError)
    {
        try
        {
            string directory = getDirectory();
            string launcherPath = ElevatedLauncherCommand.GetPath(directory);
            string trayPath = Path.Combine(directory, "CDPIUI_TrayIcon.exe");
            if (!isProtectedPath(directory, [Environment.ProcessPath, launcherPath, trayPath]))
                reportError("Cannot start the elevated tray because the installation path did not pass the protection checks.");
            else
                launch(launcherPath);
        }
        catch (Exception ex)
        {
            // For example, the user declined the elevation prompt.
            reportError($"Cannot start the tray: {ex.Message}");
        }
    }

    private static void StartElevatedTray(string launcherPath)
    {
        // The launcher removes the .NET variables of the user profile before it starts the tray.
        var psi = new ProcessStartInfo(
            launcherPath,
            ElevatedLauncherCommand.GetArguments(ElevatedLauncherCommand.TrayTarget, GetTrayStartupArguments()))
        {
            UseShellExecute = true,
            Verb = "runas"
        };
        Process.Start(psi);
    }

    private static string GetTrayStartupArguments()
    {
        string startupString = SettingsManager.Instance.GetValue<bool>("APPEARANCE", "hideToTrayOnStartup") ? "--autorun" : "--show-ui";
        if (GoodbyeDpiMigrationActivation.TryFindArgument(
            Environment.GetCommandLineArgs(), out var migrationRequest))
        {
            startupString = $"--show-ui {migrationRequest!.RawArgument}";
        }
        else if (Shared.Basic.CommandLine.GuiActivationArguments.Encode(
            Environment.GetCommandLineArgs().Skip(1)) is string guiArgs)
        {
            // The tray starts the GUI again with these, so the opened file or link is not lost.
            startupString = $"--show-ui {guiArgs}";
        }
        return startupString;
    }

    private async Task RunConnectionUntilClosedAsync()
    {
        try
        {
            await HandleConnectionAsync();
        }
        catch (Exception ex)
        {
            Logger?.CreateErrorLog(nameof(PipeClientService), $"The pipe connection failed: {ex}");
        }
        finally
        {
            CoreEvents.Instance.InvokeCriticalCoreExceptionHappens(new ErrorModel()
            {
                ErrorCode = "ERR_PROCESS_DIED",
                FriendlyDescription = "One of application process is died by unknown reason. Application can't restart this process, " +
                                      "because ERR_ACCESS_DENIED happens. Please, restart app manually.",
                Object = nameof(PipeClientService)
            });
            Dispose();
        }
    }

    private const int TrayStartupWaitMs = 15000;

    private static readonly TimeSpan SessionReadInterval = TimeSpan.FromMilliseconds(500);

    private static bool IsTrayProcessRunning()
    {
        try
        {
            var processes = Process.GetProcessesByName("CDPIUI_TrayIcon");
            bool running = processes.Length > 0;
            foreach (var process in processes)
                process.Dispose();
            return running;
        }
        catch (Exception)
        {
            return false;
        }
    }

    protected override async Task SendConnectionPacket()
    {
        // The key comes from the same read of the session file as the pipe name, so both belong to
        // the tray start that created the pipe.
        await SendMessageAsync(ServiceMessageModel.RequestAuth(_sessionKey).ToString());
    }

    internal async Task<ComponentStopResult?> ConfirmComponentStopAsync(string componentId, CancellationToken cancellationToken)
    {
        PipeStream? connection = Volatile.Read(ref _fileChangeConnection);
        if (connection == null)
            return null;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(FileChangeStopTimeout);
        CancellationToken token = budget.Token;

        try
        {
            ComponentStopResult? stopped = await _componentStops.ConfirmAsync(componentId, connection, (requestId, waitToken) =>
            {
                var request = new CONPTYMessageModel
                {
                    MessageType = CONPTYMessageIds.StopForFileChange,
                    MessageData = new()
                    {
                        { "componentId", componentId },
                        { "requestId", requestId }
                    }
                };
                return SendMessageOnConnectionAsync(request.ToString(), connection, waitToken);
            }, token);

            if (stopped == null || !ReferenceEquals(connection, Volatile.Read(ref _fileChangeConnection)))
                return null;

            // Preserve the driver-stop request on this connection. This confirms only the
            // component exit and delivery of the request. The driver has its own lifecycle.
            var stopService = new CONPTYMessageModel { MessageType = CONPTYMessageIds.StopService, MessageData = [] };
            if (!await SendMessageOnConnectionAsync(stopService.ToString(), connection, token).WaitAsync(token))
                return null;

            return !token.IsCancellationRequested && ReferenceEquals(connection, Volatile.Read(ref _fileChangeConnection))
                ? stopped : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public override void Dispose()
    {
        PipeStream? connection = Interlocked.Exchange(ref _fileChangeConnection, null);
        if (connection != null)
            _componentStops.Disconnect(connection);
        base.Dispose();
    }

    private void ReceiveFileChangeStopResult(CONPTYMessageModel result, PipeStream? connection)
    {
        if (connection == null || !ReferenceEquals(connection, Volatile.Read(ref _fileChangeConnection)))
            return;

        string? requestId = result.MessageData?["requestId"];
        string? componentId = result.MessageData?["componentId"];
        if (requestId == null || componentId == null ||
            !bool.TryParse(result.MessageData?["confirmed"], out bool confirmed) ||
            !bool.TryParse(result.MessageData?["wasRunning"], out bool wasRunning))
            return;

        _componentStops.TryComplete(requestId, componentId, connection, confirmed ? new ComponentStopResult(wasRunning) : null);
    }

    protected override async Task RunMessageActions(IPipeMessage model)
    {
        PipeStream? connection = PipeStream;
        if (model is CONPTYMessageModel { MessageType: CONPTYMessageIds.FileChangeStopResult } stopResult)
        {
            ReceiveFileChangeStopResult(stopResult, connection);
            return;
        }

        if (connection != null && model is ServiceMessageModel { MessageType: ServiceMessageIds.AuthOK })
        {
            PipeStream? previous = Interlocked.Exchange(ref _fileChangeConnection, connection);
            if (previous != null && !ReferenceEquals(previous, connection))
                _componentStops.Disconnect(previous);
        }

        Debug.WriteLine("Message actions");
        await base.RunMessageActions(model);

        CoreCommandsHandler.HandleCommand(model);

        MessageReceived?.Invoke(model);
    }
}
