using System.Diagnostics;
using System.Runtime.ExceptionServices;
using CDPIUI.TrayIcon.Helper.Basic;

namespace CDPIUI.TrayIcon.Helper;

internal interface IStoreInstallerProcess : IDisposable
{
    Task<int> WaitForExitAsync();
    bool WaitForExit(int milliseconds);
    void Kill();
}

internal sealed record StoreInstallerResult(StoreInstallerVerification Verification, int? ExitCode = null);

/// <summary>One queued installation owns its staged file and its process until the consumer exits.</summary>
internal sealed class StoreInstallerOperation(
    Func<string, string> stage,
    Action<string> release,
    Func<FileStream, string?> verifiedSigner,
    Func<string, string, IStoreInstallerProcess> start)
{
    private readonly object _gate = new();
    private IStoreInstallerProcess? _process;
    private bool _cancelled;

    internal StoreInstallerOperation() : this(
        PackageStaging.Stage, PackageStaging.Release, PackageStaging.GetVerifiedInstallerSignerSha256,
        (path, arguments) => new InstallerProcess(RunHelper.Run(path, arguments)
            ?? throw new InvalidOperationException("The installer process did not start.")))
    {
    }

    internal void Cancel()
    {
        lock (_gate)
        {
            if (_cancelled)
                return;
            _cancelled = true;
            _process?.Kill();
        }
    }

    private void ThrowIfCancelled()
    {
        if (_cancelled)
            throw new OperationCanceledException();
    }

    internal async Task<StoreInstallerResult> RunAsync(string sourcePath, StoreInstallerPublisherPolicy? policy,
        Action installing)
    {
        lock (_gate)
            ThrowIfCancelled();
        if (policy == null)
            return new(StoreInstallerVerification.NoPolicy);

        string stagedPath = stage(sourcePath);
        bool mayRelease = true;
        try
        {
            using FileStream held = PackageStaging.OpenForInstallerRead(stagedPath);
            StoreInstallerVerification verification = policy.Verify(held, () => verifiedSigner(held));
            IStoreInstallerProcess process;
            // Cancellation and launch take the same lock. Either cancellation prevents the
            // launch or it sees the started process and requests termination.
            lock (_gate)
            {
                ThrowIfCancelled();
                if (verification != StoreInstallerVerification.Approved)
                    return new(verification);

                PackageStaging.MarkInstallerPending(stagedPath);
                // Dispatch can succeed even if the caller never receives the process handle.
                mayRelease = false;
                try
                {
                    process = Path.GetExtension(stagedPath).Equals(".msi", StringComparison.OrdinalIgnoreCase)
                        ? start(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), $"/i \"{stagedPath}\" /passive /norestart")
                        : start(stagedPath, "/install /passive /norestart");
                }
                catch (Exception error)
                {
                    throw new IOException($"Installer start is unconfirmed. Retained staged input: {stagedPath}", error);
                }
                _process = process;
            }

            int? exitCode = null;
            List<Exception> failures = [];
            try
            {
                try
                {
                    installing();
                }
                catch (Exception error)
                {
                    // A status notification failure must not release a live consumer's input.
                    failures.Add(error);
                }

                try
                {
                    exitCode = await process.WaitForExitAsync().ConfigureAwait(false);
                    mayRelease = true;
                }
                catch (Exception waitError)
                {
                    failures.Add(waitError);
                    try
                    {
                        // This worker can block briefly. Do not retry launch or guess an exit code.
                        mayRelease = process.WaitForExit(30_000);
                        if (!mayRelease)
                            failures.Add(new TimeoutException("The installer did not confirm exit within 30 seconds."));
                    }
                    catch (Exception confirmationError)
                    {
                        failures.Add(confirmationError);
                    }
                }
            }
            finally
            {
                lock (_gate)
                    _process = null;
                try
                {
                    process.Dispose();
                }
                catch (Exception error)
                {
                    failures.Add(error);
                }
            }

            if (!mayRelease)
                throw new AggregateException($"Installer exit is unconfirmed. Retained staged input: {stagedPath}", failures);
            if (failures.Count == 1)
                ExceptionDispatchInfo.Capture(failures[0]).Throw();
            if (failures.Count > 1)
                throw new AggregateException("The installer operation failed.", failures);

            lock (_gate)
                ThrowIfCancelled();
            return new(verification, exitCode);
        }
        finally
        {
            if (mayRelease)
                release(stagedPath);
        }
    }

    private sealed class InstallerProcess(Process process) : IStoreInstallerProcess
    {
        public async Task<int> WaitForExitAsync()
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }

        public bool WaitForExit(int milliseconds) => process.WaitForExit(milliseconds);
        public void Kill() => process.Kill(entireProcessTree: true);
        public void Dispose() => process.Dispose();
    }
}
