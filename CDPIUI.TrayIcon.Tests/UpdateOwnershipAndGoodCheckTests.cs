using System.Diagnostics;
using CDPIUI.Shared.Basic.Filesystem;
using CDPIUI.Shared.Security;
using CDPIUI.TrayIcon.Helper;

namespace CDPIUI.TrayIcon.Tests;

public sealed class UpdateOwnershipAndGoodCheckTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cdpiui-ownership-").FullName;

    [Fact]
    public void StagingRejectsALinkAtTheSelectedSource()
    {
        string target = MakeStage("original.txt");
        string link = Path.Combine(_root, "selected.msi");
        string copy = Path.Combine(_root, "copy.msi");
        File.CreateSymbolicLink(link, target);

        Assert.Throws<IOException>(() => PackageStaging.CopyPackageSource(link, copy));
        Assert.False(File.Exists(copy));
        Assert.Equal("ordinary fixture data", File.ReadAllText(target));
    }

    [Fact]
    public void StagingRejectsALinkInTheSourceDirectoryChain()
    {
        string target = MakeStage("original.txt");
        string link = Path.Combine(_root, "selected");
        string copy = Path.Combine(_root, "copy.msi");
        Directory.CreateSymbolicLink(link, Path.GetDirectoryName(target)!);

        Assert.Throws<UnauthorizedAccessException>(() =>
            PackageStaging.CopyPackageSource(Path.Combine(link, "original.txt"), copy));
        Assert.False(File.Exists(copy));
    }

    [Fact]
    public void StagingCopiesAnOrdinaryFileOnceAndDoesNotOverwriteACollision()
    {
        string source = MakeStage("original.txt");
        string copy = Path.Combine(_root, "copy.msi");
        PackageStaging.CopyPackageSource(source, copy);
        File.WriteAllText(source, "later input");

        Assert.Throws<IOException>(() => PackageStaging.CopyPackageSource(source, copy));
        Assert.Equal("ordinary fixture data", File.ReadAllText(copy));
    }

    [Fact]
    public async Task CleanupKeepsAnMsiIfDispatchThrowsOrItsClientIsStillRunning()
    {
        string unknown = MakeStage("unknown.msi");
        string active = MakeStage("active.MSI");
        string unused = MakeStage("unused.msi");
        var failure = new IOException("No client handle");
        var error = await Assert.ThrowsAsync<IOException>(() => UpdatePackageHandoff.TryLaunchVerifiedAsync(
            unknown, _ => Task.FromResult(true), _ => throw failure, File.Delete));
        Assert.Same(failure, error);
        Assert.True(await UpdatePackageHandoff.TryLaunchVerifiedAsync(
            active, _ => Task.FromResult(true), _ => Process.GetCurrentProcess(), File.Delete));

        PackageStaging.CleanUp(_root, _ => true);

        Assert.True(File.Exists(unknown));
        Assert.True(File.Exists(active));
        Assert.False(File.Exists(unused));
    }

    [Fact]
    public async Task RefusedAndUnstartedMsiUpdatesLeaveNoReservation()
    {
        foreach (bool verified in new[] { false, true })
        {
            string staged = MakeStage("input.msi");
            string directory = Path.GetDirectoryName(staged)!;
            string marker = Path.Combine(directory, ".installer-pending");
            int calls = 0;
            Assert.False(await UpdatePackageHandoff.TryLaunchVerifiedAsync(staged, _ => Task.FromResult(verified), _ =>
            {
                calls++;
                Assert.True(File.Exists(marker));
                return null;
            }, path =>
            {
                Assert.Equal(staged, path);
                Assert.Equal(verified, File.Exists(marker));
                Directory.Delete(directory, recursive: true);
            }));
            Assert.Equal(verified ? 1 : 0, calls);
            Assert.False(Directory.Exists(directory));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("msi-pid:")]
    [InlineData("msi-pid:12345678")]
    [InlineData("unsupported info")]
    public void CleanupPreservesUnknownOrIncompleteReservations(string contents)
    {
        string staged = MakeStage("input.msi");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(staged)!, ".installer-pending"), contents);
        PackageStaging.CleanUp(_root, _ => true);
        Assert.True(File.Exists(staged));
    }

    [Fact]
    public async Task CleanupReclaimsAnMsiAfterItsRecordedClientExits()
    {
        string staged = MakeStage("update.msi");
        Assert.True(await UpdatePackageHandoff.TryLaunchVerifiedAsync(
            staged, _ => Task.FromResult(true), _ =>
            {
                var client = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "where.exe"), "/?")
                    { UseShellExecute = false, CreateNoWindow = true })!;
                Assert.True(client.WaitForExit(10_000));
                return client;
            }, File.Delete));

        PackageStaging.CleanUp(_root, _ => true);
        Assert.False(Directory.Exists(Path.GetDirectoryName(staged)));
    }

    [Fact]
    public void StartupCleanupPreservesPendingPortableHandoffAndRemovesAnUnusedStage()
    {
        string pendingArchive = MakeStage("pending.cdpipatch");
        using (FileStream held = PackageStaging.OpenForInstallerRead(pendingArchive))
            UpdatePackageSeal.Create(pendingArchive, held);
        string unusedArchive = MakeStage("unused.cdpipatch");

        PackageStaging.CleanUp(_root, _ => true);

        Assert.Equal("ordinary fixture data", File.ReadAllText(pendingArchive));
        Assert.True(File.Exists(UpdatePackageSeal.GetPath(pendingArchive)));
        Assert.False(Directory.Exists(Path.GetDirectoryName(unusedArchive)));
    }

    [Fact]
    public void StartupCleanupPreservesTheArchiveHeldByAConsumerAndContinuesToOtherStages()
    {
        string consumedArchive = MakeStage("consumed.cdpipatch");
        string unusedArchive = MakeStage("unused.cdpipatch");
        using (FileStream held = PackageStaging.OpenForInstallerRead(consumedArchive))
        {
            UpdatePackageSeal.Create(consumedArchive, held);
            Assert.True(UpdatePackageSeal.TryConsume(consumedArchive, held));
            Assert.False(File.Exists(UpdatePackageSeal.GetPath(consumedArchive)));

            PackageStaging.CleanUp(_root, _ => true);

            Assert.True(File.Exists(consumedArchive));
            Assert.False(Directory.Exists(Path.GetDirectoryName(unusedArchive)));
        }

        PackageStaging.CleanUp(_root, _ => true);

        Assert.False(Directory.Exists(Path.GetDirectoryName(consumedArchive)));
    }

    [Fact]
    public void StartupCleanupLeavesUnrecognizedAndUnprotectedLocations()
    {
        string unrelatedDirectory = Directory.CreateDirectory(Path.Combine(_root, "unrelated")).FullName;
        string unusedArchive = MakeStage("unused.cdpipatch");
        string unprotectedArchive = MakeStage("unprotected.cdpipatch");

        PackageStaging.CleanUp(_root, directory => directory != Path.GetDirectoryName(unprotectedArchive));

        Assert.True(Directory.Exists(unrelatedDirectory));
        Assert.True(File.Exists(unprotectedArchive));
        Assert.False(Directory.Exists(Path.GetDirectoryName(unusedArchive)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GoodCheckAppliesTheChildProgramRoleBeforeAcceptingItsFolder(bool chooseApplicationDirectory)
    {
        string installation = Directory.CreateDirectory(Path.Combine(_root, "Application")).FullName;
        string tool = Directory.CreateDirectory(Path.Combine(_root, "GoodCheck")).FullName;
        string selectedFolder = chooseApplicationDirectory ? installation :
            Directory.CreateDirectory(Path.Combine(installation, "components")).FullName;
        File.WriteAllText(Path.Combine(selectedFolder, "example.exe"), "inert component");
        File.WriteAllText(Path.Combine(tool, "config.ini"),
            $"[Zapret]\nZapretFolder=\"{selectedFolder}\"\nZapretExecutableName=\"example.exe\"\n");
        using ExecutableLease toolLease = ExecutableLease.CreateEmpty();
        var checkedFolders = new List<string>();

        List<ExecutableLease>? children = await ExecutableTrust.AcquireGoodCheckChildrenAsync(
            toolLease, Path.Combine(tool, "goodcheck.exe"), string.Empty, installation,
            (folder, _) =>
            {
                checkedFolders.Add(folder);
                return ExecutableLease.CreateEmpty();
            }, _ => Task.FromResult(true));

        if (chooseApplicationDirectory)
        {
            Assert.Null(children);
            Assert.Empty(checkedFolders);
        }
        else
        {
            Assert.Equal(selectedFolder, Assert.Single(checkedFolders));
            using ExecutableLease child = Assert.Single(children!);
        }
    }

    [Fact]
    public async Task GoodCheckRejectsFolderRelativeToTheCurrentDrive()
    {
        string installation = Directory.CreateDirectory(Path.Combine(_root, "Application")).FullName;
        string tool = Directory.CreateDirectory(Path.Combine(_root, "GoodCheck")).FullName;
        string drive = Path.GetPathRoot(Environment.CurrentDirectory)![..2];
        File.WriteAllText(Path.Combine(tool, "config.ini"),
            $"[Zapret]\nZapretFolder={drive}.\nZapretExecutableName=example.exe\n");
        using ExecutableLease toolLease = ExecutableLease.CreateEmpty();

        List<ExecutableLease>? children = await ExecutableTrust.AcquireGoodCheckChildrenAsync(
            toolLease, Path.Combine(tool, "goodcheck.exe"), string.Empty, installation,
            (_, _) => ExecutableLease.CreateEmpty(), _ => Task.FromResult(true));

        Assert.Null(children);
    }

    private string MakeStage(string name)
    {
        string path = Path.Combine(_root, Guid.NewGuid().ToString("N"), name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "ordinary fixture data");
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
