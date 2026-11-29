using CDPIUI.Shared.Security;

namespace CDPIUI.Tests.Shared;

public sealed class CatalogProcessOutputTests
{
    [Fact]
    public async Task ValidStatusKeepsWhitespaceAndCaseHandlingAndDrainsErrors()
    {
        using StringReader output = new("  vaLiD\r\n");
        using StringReader errors = new("ordinary verifier diagnostics");

        bool valid = await CatalogProcessOutput.ReadResultAsync(
            output, errors, Task.CompletedTask, UnexpectedStop, TimeSpan.FromSeconds(5), TimeSpan.Zero);

        Assert.True(valid);
        Assert.Equal(-1, errors.Peek());
    }

    [Fact]
    public async Task OversizedStatusIsRejectedWithoutSkippingTheRestOfTheStream()
    {
        using StringReader output = new(new string(' ', 256) + "Valid");
        using StringReader errors = new(string.Empty);

        bool valid = await CatalogProcessOutput.ReadResultAsync(
            output, errors, Task.CompletedTask, UnexpectedStop, TimeSpan.FromSeconds(5), TimeSpan.Zero);

        Assert.False(valid);
        Assert.Equal(-1, output.Peek());
    }

    [Fact]
    public async Task ReaderStillPendingAfterExitUsesTheSameDeadline()
    {
        using StringReader output = new("Valid");
        using var errors = new PendingReader();
        bool stopped = false;

        bool valid = await CatalogProcessOutput.ReadResultAsync(
            output, errors, Task.CompletedTask, () => stopped = true, TimeSpan.FromMilliseconds(50), TimeSpan.Zero);

        Assert.False(valid);
        Assert.True(stopped);
    }

    [Fact]
    public async Task OrdinaryMismatchReturnsFalseWithoutStoppingTheProcess()
    {
        using StringReader output = new("ValidationFailed");
        using StringReader errors = new(string.Empty);

        bool valid = await CatalogProcessOutput.ReadResultAsync(
            output, errors, Task.CompletedTask, UnexpectedStop, TimeSpan.FromSeconds(5), TimeSpan.Zero);

        Assert.False(valid);
    }

    [Fact]
    public async Task ProcessStillRunningAfterBothReadsUsesTheSameDeadline()
    {
        using StringReader output = new("Valid");
        using StringReader errors = new(string.Empty);
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        bool valid = await CatalogProcessOutput.ReadResultAsync(
            output, errors, exited.Task, () => exited.TrySetResult(true),
            TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(1));

        Assert.False(valid);
        Assert.True(exited.Task.IsCompleted);
    }

    [Fact]
    public async Task ReaderFaultSurfacesWhileAnotherReaderIsPending()
    {
        using var output = new FaultingReader();
        using var errors = new NonCooperativeReader();
        bool stopped = false;

        var exception = await Assert.ThrowsAsync<IOException>(() => CatalogProcessOutput.ReadResultAsync(
            output, errors, Task.CompletedTask, () => stopped = true,
            TimeSpan.FromSeconds(30), TimeSpan.Zero).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal("Verifier read failed.", exception.Message);
        Assert.True(stopped);
        Assert.True(errors.IsReading);
    }

    [Fact]
    public async Task NonCooperativeReaderDoesNotExtendCleanup()
    {
        using StringReader output = new("Valid");
        using var errors = new NonCooperativeReader();
        bool stopped = false;

        bool valid = await CatalogProcessOutput.ReadResultAsync(
            output, errors, Task.CompletedTask, () => stopped = true,
            TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(25)).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(valid);
        Assert.True(stopped);
        Assert.True(errors.IsReading);
    }

    private sealed class FaultingReader : TextReader
    {
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default) =>
            new(Task.FromException<int>(new IOException("Verifier read failed.")));
    }

    private sealed class NonCooperativeReader : TextReader
    {
        private readonly TaskCompletionSource<int> _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsReading { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            IsReading = true;
            return new(_pending.Task);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _pending.TrySetResult(0);
            base.Dispose(disposing);
        }
    }

    private static void UnexpectedStop() => throw new InvalidOperationException("This check should finish normally.");

    private sealed class PendingReader : TextReader
    {
        private readonly TaskCompletionSource<int> _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default) =>
            new(_pending.Task.WaitAsync(cancellationToken));
    }
}
