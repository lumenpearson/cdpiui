using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CDPIUI.Shared.Security;

/// <summary>Observes the catalog check's exit and redirected streams under one deadline.</summary>
internal static class CatalogProcessOutput
{
    private const int MaximumStatusCharacters = 256;

    public static async Task<bool> ReadResultAsync(
        TextReader output,
        TextReader errors,
        Task exited,
        Action stop,
        TimeSpan timeout,
        TimeSpan cleanupWait) =>
        string.Equals((await ReadOutputAsync(output, errors, exited, stop, timeout, cleanupWait,
            MaximumStatusCharacters).ConfigureAwait(false))?.Trim(), "Valid", StringComparison.OrdinalIgnoreCase);

    internal static async Task<string?> ReadOutputAsync(
        TextReader output,
        TextReader errors,
        Task exited,
        Action stop,
        TimeSpan timeout,
        TimeSpan cleanupWait,
        int maximumCharacters)
    {
        using var budget = new CancellationTokenSource(timeout);
        Task deadline = Task.Delay(Timeout.Infinite, budget.Token);
        Task<string?> status = DrainAsync(output, maximumCharacters, budget.Token);
        Task diagnostics = DrainAsync(errors, 0, budget.Token);
        Task completion = Task.WhenAll(exited, status, diagnostics);

        List<Task> pending = [status, diagnostics, exited, deadline];
        bool finished = false;
        try
        {
            while (pending.Count > 1)
            {
                Task next = await Task.WhenAny(pending).ConfigureAwait(false);

                // A known read failure must not wait for another stream or become a timeout result.
                Task? fault = pending.Find(task => task.IsFaulted);
                if (fault != null)
                    await fault.ConfigureAwait(false);
                if (next == deadline || budget.IsCancellationRequested)
                    return null;

                await next.ConfigureAwait(false);
                pending.Remove(next);
            }

            finished = true;
            return status.Result;
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            budget.Cancel();
            if (!finished)
            {
                stop();
                await ObserveCleanupAsync(completion, cleanupWait).ConfigureAwait(false);
            }
        }
    }

    private static async Task<string?> DrainAsync(
        TextReader reader,
        int maximumCharacters,
        CancellationToken cancellationToken)
    {
        var buffer = new char[MaximumStatusCharacters];
        StringBuilder? status = maximumCharacters > 0 ? new(MaximumStatusCharacters) : null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return status?.ToString();

            // Keep draining after the status exceeds its limit, but never accept a partial status.
            if (status != null && read <= maximumCharacters - status.Length)
                status.Append(buffer, 0, read);
            else
                status = null;
        }
    }

    private static async Task ObserveCleanupAsync(Task completion, TimeSpan cleanupWait)
    {
        if (await Task.WhenAny(completion, Task.Delay(cleanupWait)).ConfigureAwait(false) == completion)
        {
            _ = completion.Exception;
            return;
        }

        // Readers can finish after disposal. Observe a late fault without extending the wait.
        _ = completion.ContinueWith(
            task => { _ = task.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
