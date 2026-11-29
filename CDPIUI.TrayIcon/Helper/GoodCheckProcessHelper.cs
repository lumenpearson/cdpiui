using System.ComponentModel;
using CDPIUI.Shared.Pipe.Models;
using CDPIUI.Shared.Security;
using CDPIUI.TrayIcon.Helper.Basic;

namespace CDPIUI.TrayIcon.Helper;

public class GoodCheckProcessHelper
{
    private static GoodCheckProcessHelper? _instance;
    private static readonly object SyncRoot = new object();

    public static GoodCheckProcessHelper Instance
    {
        get
        {
            lock (SyncRoot)
            {
                _instance ??= new GoodCheckProcessHelper();
                return _instance;
            }
        }
    }

    // The run's cancellation source is also its single-run admission token.
    private CancellationTokenSource? _cancellationTokenSource;

    public GoodCheckProcessHelper()
    {
        PipeServer.Instance.Disconnected += Stop;
    }

    public async Task<bool> StartAsync(string executable, string args, string operationId)
    {
        using var cancellation = new CancellationTokenSource();
        if (Interlocked.CompareExchange(ref _cancellationTokenSource, cancellation, null) != null)
        {
            Logger.Instance.CreateWarningLog(nameof(GoodCheckProcessHelper), "Rejected GoodCheck start: another GoodCheck run is in progress.");
            return ReportFailure("ERR_UNABLE_START_PROCESS", operationId);
        }
        try
        {
            return await RunAsync(executable, args, operationId, cancellation.Token);
        }
        finally
        {
            Interlocked.CompareExchange(ref _cancellationTokenSource, null, cancellation);
        }
    }

    private async Task<bool> RunAsync(string executable, string args, string operationId, CancellationToken cancellationToken)
    {
        bool restoreTasks = false;
        try
        {
            string? error;
            cancellationToken.ThrowIfCancellationRequested();
            using (ExecutableLease? lease = await ExecutableTrust.AcquireAsync(
                executable, args, Path.GetDirectoryName(executable), "GoodCheck start"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (lease == null)
                    return ReportFailure("ERR_UNABLE_START_PROCESS", operationId);

                // In MSI installations GoodCheck's configured child components are checked and
                // locked like the programs the tray starts directly.
                List<ExecutableLease>? childLeases = Utils.IsInstalledByMsi()
                    ? await ExecutableTrust.AcquireGoodCheckChildrenAsync(lease, executable, args)
                    : [];
                if (childLeases == null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return ReportFailure("ERR_UNABLE_START_PROCESS", operationId);
                }

                using var childLeaseScope = new LeaseScope(childLeases);
                cancellationToken.ThrowIfCancellationRequested();
                await TasksHelper.Instance.StopAllTasks();
                cancellationToken.ThrowIfCancellationRequested();

                await PipeHelper.SendGoodCheckPacket(GoodCheckMessageIds.Running, operationId);
                cancellationToken.ThrowIfCancellationRequested();
                restoreTasks = true;
                await TasksHelper.Instance.ApplyStatusToAllTasks(false);
                error = await RunProcessAsync(executable, args, cancellationToken);
            }

            // Terminal packets let the GUI resume work after the approved files are released.
            if (error != null)
                return ReportFailure(error, operationId);

            await PipeHelper.SendGoodCheckPacket(GoodCheckMessageIds.Died, operationId);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await PipeHelper.SendGoodCheckPacket(GoodCheckMessageIds.Died, operationId);
            return true;
        }
        finally
        {
            if (restoreTasks)
                await TasksHelper.Instance.ApplyStatusToAllTasks(true);
        }
    }

    private static async Task<string?> RunProcessAsync(
        string executable, string args, CancellationToken cancellationToken)
    {
        GoodCheckProcessRun? run = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            run = GoodCheckProcessRun.Create();
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                run.Start(executable, args);
            }
            catch (Exception error)
            {
                Logger.Instance.CreateErrorLog(nameof(GoodCheckProcessHelper), $"Cannot start GoodCheck: {error.Message}");
                return "ERR_UNABLE_START_PROCESS";
            }

            await run.WaitForExitAsync(cancellationToken);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Win32Exception error)
        {
            Logger.Instance.CreateErrorLog(nameof(GoodCheckProcessHelper), $"GoodCheck process error: {error.Message}");
            return "ERR_WIN32_EXCEPTION";
        }
        finally
        {
            if (run != null)
            {
                try
                {
                    run.RequestStop();
                }
                finally
                {
                    await run.ConfirmAndReleaseAsync();
                }
            }
        }
    }

    private sealed class LeaseScope(List<ExecutableLease> leases) : IDisposable
    {
        public void Dispose()
        {
            foreach (ExecutableLease lease in leases)
                lease.Dispose();
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cancellation = Volatile.Read(ref _cancellationTokenSource);
        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The run already completed and released its cancellation source.
        }
        catch (Exception error)
        {
            Logger.Instance.CreateWarningLog(nameof(GoodCheckProcessHelper), $"Cannot cancel the GoodCheck run: {error.Message}");
        }
    }

    private static bool ReportFailure(string error, string operationId)
    {
        _ = PipeHelper.SendGoodCheckPacket(GoodCheckMessageIds.DiedViaError, operationId, error);
        return false;
    }
}
