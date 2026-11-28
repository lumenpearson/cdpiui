#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;

namespace CDPIUI.ViewModels.BlockCheck2;

// Requests and their callbacks run on the result window's dispatcher.
internal sealed class BlockCheck2ReportWindowRequests<TReport>(
    Func<string, CancellationToken, Task<TReport>> import,
    Action<bool> setLoading,
    Action<TReport, long> present,
    Action<Exception> showError)
{
    private bool _ready;
    private bool _closed;
    private (string Path, long Request)? _pendingFile;
    private CancellationTokenSource? _reading;

    public long Current { get; private set; }

    public bool IsCurrent(long request) => !_closed && request == Current;

    public long BeginRequest()
    {
        long request = ++Current;
        _pendingFile = null;
        _reading?.Cancel();
        return request;
    }

    public Task OpenFileAsync(string path)
    {
        long request = BeginRequest();
        if (!IsCurrent(request))
        {
            return Task.CompletedTask;
        }

        _pendingFile = (path, request);
        setLoading(true);
        return StartPendingFile() ?? Task.CompletedTask;
    }

    public Task? MarkReady()
    {
        _ready = true;
        return StartPendingFile();
    }

    public void Close()
    {
        _closed = true;
        _pendingFile = null;
        _reading?.Cancel();
    }

    private Task? StartPendingFile()
    {
        if (!_ready || _pendingFile is not { } file || !IsCurrent(file.Request))
        {
            return null;
        }

        _pendingFile = null;
        return ImportAsync(file.Path, file.Request);
    }

    private async Task ImportAsync(string path, long request)
    {
        using var reading = new CancellationTokenSource();
        _reading = reading;
        TReport report;
        try
        {
            report = await import(path, reading.Token);
        }
        catch (Exception exception)
        {
            if (IsCurrent(request))
            {
                try
                {
                    showError(exception);
                }
                finally
                {
                    if (IsCurrent(request))
                    {
                        setLoading(false);
                    }
                }
            }
            return;
        }
        finally
        {
            if (ReferenceEquals(_reading, reading))
            {
                _reading = null;
            }
        }

        if (!IsCurrent(request))
        {
            return;
        }

        setLoading(false);
        if (IsCurrent(request))
        {
            present(report, request);
        }
    }
}
