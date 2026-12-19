using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using CDPIUI.Shared.Pipe;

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
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                try
                {
                    if (!await server.AskIdleGuiToCloseAsync(deadline.Token).ConfigureAwait(false))
                        continue;
                    stop.ThrowIfCancellationRequested();
                    owner.BeginInvoke(new Action(Application.Exit));
                    return;
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    // A busy GUI keeps its connection and can accept a later upgrade attempt.
                    Logger.Instance.CreateWarningLog(nameof(TrayUpgradeExit), "The GUI did not close for Setup.");
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Logger.Instance.CreateWarningLog(nameof(TrayUpgradeExit), $"Cannot receive a Setup exit request: {ex.Message}");
        }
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
