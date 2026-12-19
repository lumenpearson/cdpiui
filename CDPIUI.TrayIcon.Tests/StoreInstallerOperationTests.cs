using System.Security.Cryptography;
using CDPIUI.Shared.Localization;
using CDPIUI.TrayIcon.Helper;

namespace CDPIUI.TrayIcon.Tests;

public sealed class StoreInstallerOperationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("store-installer-");
    private readonly RecordingProcess _consumer = new();
    private readonly byte[] _approved = "inert installer fixture"u8.ToArray();
    private readonly string _signer = new('A', 64);
    private string? _stage;
    private int _starts;
    private int _installing;
    private int _releases;
    private string? _program;
    private string? _arguments;

    private StoreInstallerPublisherPolicy Policy =>
        new([new(Convert.ToHexString(SHA256.HashData(_approved)), _signer)]);

    [Theory]
    [InlineData("driver.msi", 3010)]
    [InlineData("runtime.EXE", 0)]
    public async Task ApprovedCopyIsHeldThroughTheRecordedConsumerExit(string fileName, int exitCode)
    {
        var operation = CreateOperation(held =>
        {
            Assert.Equal(_stage, held.Name);
            Assert.Equal(0, held.Position);
            AssertHeld();
            return _signer;
        });
        Task<StoreInstallerResult> result = operation.RunAsync(fileName, Policy, Installing);
        Assert.False(result.IsCompleted);
        Assert.Equal(1, _starts);
        Assert.Equal(1, _installing);
        Assert.Equal(0, _releases);
        AssertHeld();
        if (fileName.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Equal(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), _program);
            Assert.Equal($"/i \"{_stage}\" /passive /norestart", _arguments);
        }
        else
        {
            Assert.Equal(_stage, _program);
            Assert.Equal("/install /passive /norestart", _arguments);
        }

        _consumer.Exit.SetResult(exitCode);
        Assert.Equal(new StoreInstallerResult(StoreInstallerVerification.Approved, exitCode), await result);
        Assert.True(_consumer.Disposed);
        Assert.Equal(1, _releases);
    }

    [Theory]
    [InlineData(nameof(StoreInstallerVerification.NoPolicy), "StoreInstallerNoPublisherPolicy")]
    [InlineData(nameof(StoreInstallerVerification.FileMismatch), "StoreInstallerUnexpectedFile")]
    [InlineData(nameof(StoreInstallerVerification.SignatureUnavailable), "StoreInstallerSignatureUnavailable")]
    [InlineData(nameof(StoreInstallerVerification.PublisherMismatch), "StoreInstallerUnexpectedPublisher")]
    public async Task RefusalNeverStartsAnInstallerAndHasBothTranslations(string reason, string key)
    {
        var expected = Enum.Parse<StoreInstallerVerification>(reason);
        int checks = 0;
        var operation = CreateOperation(_ =>
        {
            checks++;
            return expected == StoreInstallerVerification.SignatureUnavailable ? null : new string('B', 64);
        }, differentBytes: expected == StoreInstallerVerification.FileMismatch);
        _consumer.Exit.SetResult(0);
        StoreInstallerResult result = await operation.RunAsync("fixture.msi",
            expected == StoreInstallerVerification.NoPolicy ? null : Policy, Installing);

        Assert.Equal(expected, result.Verification);
        Assert.Null(result.ExitCode);
        Assert.Equal(0, _starts);
        Assert.Equal(0, _installing);
        Assert.Equal(expected == StoreInstallerVerification.NoPolicy ? 0 : 1, _releases);
        Assert.Equal(expected is StoreInstallerVerification.NoPolicy or StoreInstallerVerification.FileMismatch ? 0 : 1, checks);
        Assert.Equal(key, MsiInstallerHelper.RefusalMessageKey(result.Verification));
        string english = ReswLocalizer.Get("Tray", key, "en");
        string russian = ReswLocalizer.Get("Tray", key, "ru");
        Assert.NotEqual(key, english);
        Assert.False(string.IsNullOrWhiteSpace(english));
        Assert.False(string.IsNullOrWhiteSpace(russian));
        Assert.NotEqual(english, russian);
    }

    [Fact]
    public async Task CancellationBeforeTheWorkerStartsSkipsStaging()
    {
        var operation = CreateOperation(_ => _signer);
        operation.Cancel();
        _consumer.Exit.SetResult(0);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            operation.RunAsync("cancel.msi", Policy, Installing));
        Assert.Null(_stage);
        Assert.Equal(0, _starts);
        Assert.Equal(0, _releases);
    }

    [Fact]
    public async Task CancellationDuringVerificationPreventsLaunch()
    {
        StoreInstallerOperation? operation = null;
        operation = CreateOperation(_ =>
        {
            AssertHeld();
            operation!.Cancel();
            return _signer;
        });
        _consumer.Exit.SetResult(0);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            operation.RunAsync("cancel.msi", Policy, Installing));
        Assert.Equal(0, _starts);
        Assert.Equal(0, _installing);
        Assert.Equal(1, _releases);
    }

    [Fact]
    public async Task CancellationAfterStartWaitsForExitAndCannotReportSuccess()
    {
        var operation = CreateOperation(_ => _signer);
        var result = operation.RunAsync("runtime.exe", Policy, Installing);
        operation.Cancel();
        operation.Cancel();

        Assert.Equal(1, _consumer.Kills);
        Assert.False(result.IsCompleted);
        AssertHeld();
        _consumer.Exit.SetResult(0);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result);
        Assert.True(_consumer.Disposed);
        Assert.Equal(1, _releases);
    }

    [Fact]
    public async Task AStatusFailureDoesNotReleaseTheRunningConsumersFile()
    {
        var operation = CreateOperation(_ => _signer);
        var result = operation.RunAsync("runtime.exe", Policy, () => throw new IOException("status unavailable"));
        Assert.False(result.IsCompleted);
        AssertHeld();
        _consumer.Exit.SetResult(0);
        await Assert.ThrowsAsync<IOException>(() => result);
        Assert.True(_consumer.Disposed);
        Assert.Equal(1, _releases);
    }

    private StoreInstallerOperation CreateOperation(Func<FileStream, string?> signer, bool differentBytes = false) =>
        new(source =>
        {
            _stage = Path.Combine(_root.FullName, source);
            File.WriteAllBytes(_stage, differentBytes ? "different fixture"u8.ToArray() : _approved);
            return _stage;
        }, path =>
        {
            Assert.Equal(_stage, path);
            using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            _releases++;
        }, signer, (program, arguments) =>
        {
            _starts++;
            _program = program;
            _arguments = arguments;
            AssertHeld();
            return _consumer;
        });

    private void Installing() => _installing++;

    private void AssertHeld()
    {
        Assert.Equal(_approved, File.ReadAllBytes(_stage!));
        Assert.Throws<IOException>(() => File.Open(_stage!, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose());
        Assert.Throws<IOException>(() => File.Delete(_stage!));
    }

    private sealed class RecordingProcess : IStoreInstallerProcess
    {
        public TaskCompletionSource<int> Exit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public int Kills { get; private set; }
        public Task<int> WaitForExitAsync() => Exit.Task;
        public void Kill() => Kills++;
        public void Dispose() => Disposed = true;
    }

    public void Dispose() => _root.Delete(recursive: true);
}
