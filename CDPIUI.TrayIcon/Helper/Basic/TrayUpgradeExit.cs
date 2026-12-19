using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using CDPIUI.Shared.Pipe;

namespace CDPIUI.TrayIcon.Helper.Basic;

// A setup request can only invoke the normal Exit action. The GUI command pipe is separate.
internal static class TrayUpgradeExit
{
    internal static async Task ListenAsync(Control owner, Action requestExit, CancellationToken stop)
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            string name = FormattableString.Invariant(
                $"CDPIUI.TrayUpgrade.v1.{self.Id}.{self.StartTime.ToFileTimeUtc()}");
            await WaitForRequestAsync(name, Path.Combine(Environment.SystemDirectory, "msiexec.exe"), stop)
                .ConfigureAwait(false);
            if (!stop.IsCancellationRequested)
                owner.BeginInvoke(requestExit);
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
