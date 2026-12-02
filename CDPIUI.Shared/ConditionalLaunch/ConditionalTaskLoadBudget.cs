using System;
using System.IO;

namespace CDPIUI.Shared.ConditionalLaunch;

internal sealed class ConditionalTaskLoadLimits(int files, long fileBytes, long totalBytes, int objects)
{
    internal static ConditionalTaskLoadLimits Default { get; } = new(
        files: 256, fileBytes: 1024 * 1024, totalBytes: 8 * 1024 * 1024, objects: 4096);

    internal int Files { get; } = files;
    internal long FileBytes { get; } = fileBytes;
    internal long TotalBytes { get; } = totalBytes;
    internal int Objects { get; } = objects;
}

// A limit rejects the snapshot. Parse and validation errors can still skip an individual task.
internal sealed class ConditionalTaskLoadLimitException(string message) : IOException(message)
{
}

internal sealed class ConditionalTaskLoadBudget(ConditionalTaskLoadLimits limits)
{
    private long _totalBytes;
    private int _objects;

    internal void ReadFile(string filePath, MemoryStream snapshot)
    {
        using var input = new FileStream(
            filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.SequentialScan);
        Span<byte> buffer = stackalloc byte[4096];
        long fileBytes = 0;
        while (true)
        {
            long fileRemaining = limits.FileBytes - fileBytes;
            long totalRemaining = limits.TotalBytes - _totalBytes;
            long remaining = Math.Min(fileRemaining, totalRemaining);
            // Probe one byte past the remaining allowance to distinguish the exact limit from rejection.
            int bytesToRead = (int)Math.Min(remaining, buffer.Length - 1) + 1;
            int read = input.Read(buffer[..bytesToRead]);
            if (read == 0)
                break;

            if (read > fileRemaining)
                throw new ConditionalTaskLoadLimitException(FormattableString.Invariant(
                    $"Conditional task file '{Path.GetFileName(filePath)}' exceeds the per-file byte limit of {limits.FileBytes}."));
            if (read > totalRemaining)
                throw new ConditionalTaskLoadLimitException(FormattableString.Invariant(
                    $"Conditional task loading exceeds the total byte limit of {limits.TotalBytes}."));

            fileBytes = checked(fileBytes + read);
            _totalBytes = checked(_totalBytes + read);
            snapshot.Write(buffer[..read]);
        }

        snapshot.Position = 0;
    }

    internal void CountTask(ConditionalTask task)
    {
        CountObjects(1);
        CountModel(task.LegacyTrigger);
        if (task.Triggers is { } triggers)
            foreach (var trigger in triggers)
                CountModel(trigger);
        if (task.Actions is { } actions)
            foreach (var action in actions)
                CountModel(action);
    }

    private void CountModel(ConditionalParameterizedModel? model)
    {
        if (model != null)
            CountObjects(checked(1 + (model.Parameters?.Count ?? 0)));
    }

    private void CountObjects(int count)
    {
        if (count > limits.Objects - _objects)
            throw new ConditionalTaskLoadLimitException(FormattableString.Invariant(
                $"Conditional task loading exceeds the limit of {limits.Objects} task objects."));

        _objects = checked(_objects + count);
    }
}
