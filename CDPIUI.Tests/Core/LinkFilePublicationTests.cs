using System.ComponentModel;
using System.Runtime.InteropServices;
using CDPIUI.Core.Features;

namespace CDPIUI.Tests.Core;

public sealed class LinkFilePublicationTests : IDisposable
{
    private readonly DirectoryInfo _directory =
        Directory.CreateTempSubdirectory("cdpiui-link-publication-tests-");

    private string Destination => Path.Combine(_directory.FullName, "working.txt");
    private string OldBackup => Destination + ".bak";

    [Fact]
    public void FirstPublicationKeepsTheDisplacedOriginalAtTheConventionalBackupPath()
    {
        File.WriteAllText(Destination, "original");

        string? backup = LinkFilePublication.Publish(
            Destination, hasRecordedLink: false, CreatePreview);

        Assert.Equal(OldBackup, backup);
        Assert.Equal("original", File.ReadAllText(OldBackup));
        Assert.Equal("new entry", File.ReadAllText(Destination));
    }

    [Fact]
    public void FirstPublicationDoesNotOverwriteTheExistingBackup()
    {
        WriteOriginalAndBackup();

        Assert.ThrowsAny<IOException>(() =>
            LinkFilePublication.Publish(Destination, hasRecordedLink: false, CreatePreview));

        Assert.Equal("original", File.ReadAllText(Destination));
        Assert.Equal("existing backup", File.ReadAllText(OldBackup));
        Assert.Equal(2, _directory.GetFiles().Length);
    }

    [Fact]
    public void PublicationCanCreateAMissingDestination()
    {
        Assert.Null(LinkFilePublication.Publish(Destination, hasRecordedLink: false, CreatePreview));

        Assert.Equal("new entry", File.ReadAllText(Destination));
        Assert.Single(_directory.GetFiles());
    }

    [Fact]
    public void RelinkingKeepsTheRecordedBackup()
    {
        WriteOriginalAndBackup();

        Assert.Null(LinkFilePublication.Publish(Destination, hasRecordedLink: true, CreatePreview));

        Assert.Equal("existing backup", File.ReadAllText(OldBackup));
        Assert.Equal("new entry", File.ReadAllText(Destination));
        Assert.Equal(2, _directory.GetFiles().Length);
    }

    [Fact]
    public void PreparationFailureKeepsTheWorkingEntryAndBackup()
    {
        WriteOriginalAndBackup();
        var failure = new IOException("The fixture could not prepare an entry.");

        Assert.Same(failure, Assert.Throws<IOException>(() =>
            LinkFilePublication.Publish(Destination, hasRecordedLink: false, _ => throw failure)));

        Assert.Equal("original", File.ReadAllText(Destination));
        Assert.Equal("existing backup", File.ReadAllText(OldBackup));
        Assert.Equal(2, _directory.GetFiles().Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublicationFailureRestoresThePreviousEntryWithoutChangingTheBackup(bool hasRecordedLink)
    {
        File.WriteAllText(Destination, "original");
        if (hasRecordedLink)
            File.WriteAllText(OldBackup, "existing backup");
        var failure = new IOException("The fixture could not publish the entry.");
        string? prepared = null;

        Assert.Same(failure, Assert.Throws<IOException>(() => LinkFilePublication.Publish(
            Destination, hasRecordedLink, path =>
            {
                prepared = path;
                CreatePreview(path);
            },
            (source, target) =>
            {
                if (source == prepared)
                    throw failure;

                File.Move(source, target);
            })));

        Assert.Equal("original", File.ReadAllText(Destination));
        if (hasRecordedLink)
            Assert.Equal("existing backup", File.ReadAllText(OldBackup));
        else
            Assert.False(File.Exists(OldBackup));
        Assert.Equal(hasRecordedLink ? 2 : 1, _directory.GetFiles().Length);
    }

    [Fact]
    public void OccupiedRollbackDestinationKeepsTheOriginalAndPreparedEntry()
    {
        WriteOriginalAndBackup();
        var failure = new IOException("The fixture could not publish the entry.");
        string? prepared = null;
        string? retained = null;

        var error = Assert.Throws<IOException>(() => LinkFilePublication.Publish(
            Destination, hasRecordedLink: true, path =>
            {
                prepared = path;
                CreatePreview(path);
            },
            (source, target) =>
            {
                if (source == prepared)
                {
                    File.WriteAllText(target, "separate entry");
                    throw failure;
                }
                if (source == Destination)
                    retained = target;

                File.Move(source, target);
            }));

        Assert.NotNull(retained);
        Assert.NotNull(prepared);
        Assert.Equal("separate entry", File.ReadAllText(Destination));
        Assert.Equal("original", File.ReadAllText(retained));
        Assert.Equal("new entry", File.ReadAllText(prepared));
        Assert.Equal("existing backup", File.ReadAllText(OldBackup));
        Assert.Contains(retained, error.Message, StringComparison.Ordinal);
        Assert.Contains(prepared, error.Message, StringComparison.Ordinal);
        var causes = Assert.IsType<AggregateException>(error.InnerException);
        Assert.Equal(2, causes.InnerExceptions.Count);
        Assert.Same(failure, causes.InnerExceptions[0]);
        Assert.IsAssignableFrom<IOException>(causes.InnerExceptions[1]);
    }

    [Fact]
    public void PublicationDoesNotDisplaceADirectory()
    {
        Directory.CreateDirectory(Destination);
        string child = Path.Combine(Destination, "marker.txt");
        File.WriteAllText(child, "keep");

        Assert.Throws<IOException>(() =>
            LinkFilePublication.Publish(Destination, hasRecordedLink: false, CreatePreview));

        Assert.Equal("keep", File.ReadAllText(child));
        Assert.Empty(_directory.GetFiles());
    }

    [Fact]
    public void WindowsHardLinkRemainsARealLinkAfterPublication()
    {
        if (!OperatingSystem.IsWindows())
            return;

        File.WriteAllText(Destination, "original");
        string target = Path.Combine(_directory.FullName, "target.txt");
        File.WriteAllText(target, "target");

        string? backup = LinkFilePublication.Publish(Destination, hasRecordedLink: false, path =>
        {
            if (!CreateHardLink(path, target, nint.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        });

        Assert.Equal(OldBackup, backup);
        Assert.Equal("original", File.ReadAllText(OldBackup));
        File.WriteAllText(target, "updated target");
        Assert.Equal("updated target", File.ReadAllText(Destination));
    }

    private void WriteOriginalAndBackup()
    {
        File.WriteAllText(Destination, "original");
        File.WriteAllText(OldBackup, "existing backup");
    }

    private static void CreatePreview(string path) => File.WriteAllText(path, "new entry");

    public void Dispose() => _directory.Delete(recursive: true);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string linkPath, string targetPath, nint securityAttributes);
}
