using CDPIUI.Shared.Basic.Filesystem;
using CDPIUI.Shared.Security;
using CDPIUI.TrayIcon.Helper;

namespace CDPIUI.TrayIcon.Tests;

public sealed class UpdateOwnershipAndGoodCheckTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cdpiui-ownership-").FullName;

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
