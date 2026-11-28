using System.ComponentModel;
using System.Runtime.InteropServices;
using CDPIUI.Core.Features;

namespace CDPIUI.Tests.Core;

public class LinkFileRestorationTests : IDisposable
{
    private readonly DirectoryInfo _directory =
        Directory.CreateTempSubdirectory("cdpiui-link-restoration-tests-");

    private string LinkPath => Path.Combine(_directory.FullName, "current.txt");
    private string BackupPath => Path.Combine(_directory.FullName, "original.txt");

    [Fact]
    public void RestorePublishesTheOriginalAndPreservesTheHardLinkTarget()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string targetPath = Path.Combine(_directory.FullName, "target.txt");
        File.WriteAllText(targetPath, "current");
        File.WriteAllText(BackupPath, "original");
        if (!CreateHardLink(LinkPath, targetPath, nint.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        string? retained = LinkFileRestoration.Restore(BackupPath, LinkPath);

        Assert.NotNull(retained);
        Assert.Equal("original", File.ReadAllText(LinkPath));
        Assert.Equal("current", File.ReadAllText(retained));
        Assert.False(File.Exists(BackupPath));

        File.Delete(retained);

        Assert.Equal("current", File.ReadAllText(targetPath));
    }

    [Fact]
    public void RestoreRecreatesAnAbsentDestinationWithoutRetainingAnEntry()
    {
        File.WriteAllText(BackupPath, "original");

        Assert.Null(LinkFileRestoration.Restore(BackupPath, LinkPath));

        Assert.Equal("original", File.ReadAllText(LinkPath));
        Assert.False(File.Exists(BackupPath));
    }

    [Fact]
    public void RestoreSupportsLongFileNames()
    {
        string longLinkPath = Path.Combine(_directory.FullName, new string('x', 215));
        File.WriteAllText(longLinkPath, "current");
        File.WriteAllText(BackupPath, "original");

        string? retained = LinkFileRestoration.Restore(BackupPath, longLinkPath);

        Assert.NotNull(retained);
        Assert.Equal("original", File.ReadAllText(longLinkPath));
        Assert.Equal("current", File.ReadAllText(retained));
    }

    [Fact]
    public void MissingBackupKeepsTheCurrentEntry()
    {
        File.WriteAllText(LinkPath, "current");

        Assert.Throws<FileNotFoundException>(() => LinkFileRestoration.Restore(BackupPath, LinkPath));

        Assert.Equal("current", File.ReadAllText(LinkPath));
        Assert.Single(_directory.GetFiles());
    }

    [Fact]
    public void EqualBackupAndDestinationPathsKeepTheCurrentEntry()
    {
        File.WriteAllText(LinkPath, "current");
        string samePath = Path.Combine(_directory.FullName, ".", Path.GetFileName(LinkPath));

        Assert.Throws<IOException>(() => LinkFileRestoration.Restore(samePath, LinkPath));

        Assert.Equal("current", File.ReadAllText(LinkPath));
        Assert.Single(_directory.GetFiles());
    }

    [Fact]
    public void FailedPublicationRestoresTheCurrentEntry()
    {
        WriteFiles();
        var publicationError = new IOException("The fixture rejected the backup move.");

        var error = Assert.Throws<IOException>(() => LinkFileRestoration.Restore(
            BackupPath, LinkPath, (source, destination) =>
            {
                if (source == BackupPath)
                    throw publicationError;

                File.Move(source, destination);
            }));

        Assert.Same(publicationError, error);
        Assert.Equal("current", File.ReadAllText(LinkPath));
        Assert.Equal("original", File.ReadAllText(BackupPath));
        Assert.Equal(2, _directory.GetFiles().Length);
    }

    [Fact]
    public void FailedRollbackRetainsBothFilesAndReportsTheirPaths()
    {
        WriteFiles();
        var publicationError = new IOException("The fixture rejected the backup move.");
        var rollbackError = new IOException("The fixture rejected the rollback move.");

        var error = Assert.Throws<IOException>(() => LinkFileRestoration.Restore(
            BackupPath, LinkPath, (source, destination) =>
            {
                if (source == BackupPath)
                    throw publicationError;
                if (destination == LinkPath)
                    throw rollbackError;

                File.Move(source, destination);
            }));

        var retained = Assert.Single(_directory.GetFiles("*.previous-*"));
        Assert.Equal("current", File.ReadAllText(retained.FullName));
        Assert.Equal("original", File.ReadAllText(BackupPath));
        Assert.False(File.Exists(LinkPath));
        Assert.Contains(retained.FullName, error.Message, StringComparison.Ordinal);
        Assert.Contains(BackupPath, error.Message, StringComparison.Ordinal);
        Assert.Contains(LinkPath, error.Message, StringComparison.Ordinal);
        var causes = Assert.IsType<AggregateException>(error.InnerException);
        Assert.Equal<Exception>(new[] { publicationError, rollbackError }, causes.InnerExceptions);
    }

    private void WriteFiles()
    {
        File.WriteAllText(LinkPath, "current");
        File.WriteAllText(BackupPath, "original");
    }

    public void Dispose() => _directory.Delete(recursive: true);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string linkPath, string targetPath, nint securityAttributes);
}
