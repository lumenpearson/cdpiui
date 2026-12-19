using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using CDPIUI.Shared.Pipe;
using CDPIUI.Shared.Pipe.Models;

namespace CDPIUI.TrayIcon.Helper.Basic;

// Setup has a dedicated endpoint. It cannot issue GUI commands or force an editor to exit.
internal static class TrayUpgradeExit
{
    internal static async Task ListenAsync(Control owner, PipeServer server, CancellationToken stop)
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            string name = FormattableString.Invariant(
                $"CDPIUI.TrayUpgrade.v2.{self.Id}.{self.StartTime.ToFileTimeUtc()}");
            string installer = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
            while (!stop.IsCancellationRequested)
            {
                await WaitForRequestAsync(name, installer, stop).ConfigureAwait(false);
                var request = ApplicationMessageModel.CreateUpgradeClose(Environment.TickCount64);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(ApplicationMessageModel.UpgradeTimeoutMilliseconds);
                try
                {
                    if (!await server.AskIdleGuiToCloseAsync(request, deadline.Token).ConfigureAwait(false))
                        continue;
                    if (await TryQueueExitAsync(callback => owner.BeginInvoke(callback), Application.Exit,
                        request, deadline.Token).ConfigureAwait(false))
                        return;
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    Logger.Instance.CreateWarningLog(nameof(TrayUpgradeExit), "The Setup exit request timed out.");
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Logger.Instance.CreateWarningLog(nameof(TrayUpgradeExit), $"Cannot receive a Setup exit request: {ex.Message}");
        }
    }

    internal static Task<bool> TryQueueExitAsync(Action<Action> enqueue, Action exit,
        ApplicationMessageModel request, CancellationToken deadline)
    {
        deadline.ThrowIfCancellationRequested();
        var accepted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        enqueue(() =>
        {
            // BeginInvoke cannot retract a callback when Setup times out. Recheck on the UI thread.
            bool current = !deadline.IsCancellationRequested && request.IsCurrentUpgradeClose(Environment.TickCount64);
            accepted.TrySetResult(current);
            if (current)
                exit();
        });
        return accepted.Task.WaitAsync(deadline);
    }

    internal static async Task WaitForRequestAsync(string name, string installer, CancellationToken stop)
    {
        using var pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, PipeAccessPolicy.CreatePipeSecurity());
        byte[] command = new byte[1];
        while (true)
        {
            await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                if (await pipe.ReadAsync(command, deadline.Token).ConfigureAwait(false) == 1 && command[0] == 1 &&
                    GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) &&
                    string.Equals(PipePeerVerifier.GetProcessImagePath(pid), installer, StringComparison.OrdinalIgnoreCase))
                    return;
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
            catch (IOException) { /* A client left before sending its request. */ }
            pipe.Disconnect();
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafeHandle pipe, out uint processId);
}
