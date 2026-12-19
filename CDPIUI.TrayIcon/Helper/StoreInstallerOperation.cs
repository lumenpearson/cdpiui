using System.Diagnostics;
using CDPIUI.TrayIcon.Helper.Basic;

namespace CDPIUI.TrayIcon.Helper;

internal interface IStoreInstallerProcess : IDisposable
{
    Task<int> WaitForExitAsync();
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

                process = Path.GetExtension(stagedPath).Equals(".msi", StringComparison.OrdinalIgnoreCase)
                    ? start(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), $"/i \"{stagedPath}\" /passive /norestart")
                    : start(stagedPath, "/install /passive /norestart");
                _process = process;
            }

            int exitCode;
            try
            {
                try
                {
                    installing();
                }
                finally
                {
                    // A status notification failure must not release a live consumer's input.
                    exitCode = await process.WaitForExitAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                lock (_gate)
                    _process = null;
                process.Dispose();
            }

            lock (_gate)
                ThrowIfCancelled();
            return new(verification, exitCode);
        }
        finally
        {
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

        public void Kill() => process.Kill(entireProcessTree: true);
        public void Dispose() => process.Dispose();
    }
}
