using System.IO.Compression;
using Update;

namespace CDPIUI.Tests.Tools;

public sealed class UpdateLaunchPolicyTests : IDisposable
{
    private readonly string _applicationDirectory = Path.Combine(
        Path.GetTempPath(), "cdpiui-update-launch", Guid.NewGuid().ToString("N"));

    public UpdateLaunchPolicyTests()
    {
        Directory.CreateDirectory(_applicationDirectory);
    }

    public void Dispose()
    {
        Directory.Delete(_applicationDirectory, true);
    }

    private string UpdaterPath => Path.Combine(_applicationDirectory, "Update.exe");

    [Fact]
    public void VerifiedTrayHandoffIsAccepted()
    {
        string archive = CreateStagedArchive();
        string[] arguments =
        [
            "--directory-to-zip", archive,
            "--destination-directory", _applicationDirectory,
            "--language", "en-us",
        ];

        Assert.True(TryCreate(
            arguments,
            _applicationDirectory,
            UpdaterPath,
            out UpdateLaunchRequest request));
        using IDisposable archiveOwner = Assert.IsAssignableFrom<IDisposable>(request);
        Assert.Equal(Path.GetFullPath(archive), request.Archive.Name);
        Assert.True(request.Archive.CanRead);
        Assert.False(request.Archive.CanWrite);
        Assert.Equal(0, request.Archive.Position);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_applicationDirectory)), request.DestinationPath);
        Assert.False(TryCreate(arguments, _applicationDirectory, UpdaterPath, out _));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public void RefusedPathDoesNotConsumeTheSeal(bool applicationProtected, int expectedChecks)
    {
        string archive = CreateStagedArchive();
        int checks = 0;

        Assert.False(UpdateLaunchPolicy.TryCreate(
            ["--directory-to-zip", archive, "--destination-directory", _applicationDirectory],
            _applicationDirectory,
            UpdaterPath,
            (_, _) => ++checks == 1 && applicationProtected,
            out _));

        Assert.Equal(expectedChecks, checks);
        Assert.True(File.Exists(UpdatePackageSeal.GetPath(archive)));
    }

    [Fact]
    public async Task ValidatedArchiveRemainsOpenThroughExtraction()
    {
        string path = GetStagedArchivePath();
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("CDPIUI/Assets/fixture.txt").Open()))
            writer.Write("ordinary fixture");
        SealArchive(path);

        Assert.True(TryCreate(
            ["--directory-to-zip", path, "--destination-directory", _applicationDirectory],
            _applicationDirectory,
            UpdaterPath,
            out UpdateLaunchRequest request));
        using var owner = request;
        var installer = new InstallHelper();
        installer.Init(owner, "CDPIUI_TrayIcon.exe");
        var readStates = new List<bool>();
        installer.CurrentFileChanged = _ => readStates.Add(owner.Archive.CanRead);

        List<string> stagedFiles = await installer.StageAsync();

        Assert.Equal(["Assets/fixture.txt"], stagedFiles);
        Assert.Equal([true], readStates);
        Assert.Equal("ordinary fixture", File.ReadAllText(Path.Combine(
            _applicationDirectory, ".update-staging", "Assets", "fixture.txt")));
        Assert.False(owner.Archive.CanRead);
    }

    [Fact]
    public void UserSelectedArchiveIsRejected()
    {
        string archive = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.cdpipatch");
        File.WriteAllText(archive, "untrusted");
        try
        {
            Assert.False(TryCreate(
                ["--directory-to-zip", archive, "--destination-directory", _applicationDirectory],
                _applicationDirectory,
                UpdaterPath,
                out _));
        }
        finally
        {
            File.Delete(archive);
        }
    }

    [Fact]
    public void UserSelectedDestinationIsRejected()
    {
        string archive = CreateStagedArchive();
        string destination = Path.Combine(Path.GetTempPath(), "attacker-destination");

        Assert.False(TryCreate(
            ["--directory-to-zip", archive, "--destination-directory", destination],
            _applicationDirectory,
            UpdaterPath,
            out _));
    }

    [Fact]
    public void UnsealedStagingPathIsRejected()
    {
        string directory = Path.Combine(_applicationDirectory, ".staging", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string archive = Path.Combine(directory, "package.cdpipatch");
        File.WriteAllText(archive, "untrusted");

        Assert.False(TryCreate(
            ["--directory-to-zip", archive, "--destination-directory", _applicationDirectory],
            _applicationDirectory,
            UpdaterPath,
            out _));
    }

    [Fact]
    public void LinkedStagedArchiveIsRejected()
    {
        string source = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.cdpipatch");
        File.WriteAllText(source, "untrusted");
        try
        {
            string directory = Path.Combine(_applicationDirectory, ".staging", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string archive = Path.Combine(directory, "package.cdpipatch");
            File.CreateSymbolicLink(archive, source);
            SealArchive(archive);

            Assert.False(TryCreate(
                ["--directory-to-zip", archive, "--destination-directory", _applicationDirectory],
                _applicationDirectory,
                UpdaterPath,
                out _));
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Fact]
    public void UnknownArgumentIsRejected()
    {
        string archive = CreateStagedArchive();

        Assert.False(TryCreate(
            [
                "--directory-to-zip", archive,
                "--destination-directory", _applicationDirectory,
                "--other", "value",
            ],
            _applicationDirectory,
            UpdaterPath,
            out _));
    }

    [Fact]
    public void RenamedUpdaterIsRejected()
    {
        string archive = CreateStagedArchive();
        string renamedUpdater = Path.Combine(_applicationDirectory, "component.exe");

        Assert.False(TryCreate(
            ["--directory-to-zip", archive, "--destination-directory", _applicationDirectory],
            _applicationDirectory,
            renamedUpdater,
            out _));
    }

    [Fact]
    public void PackageChangedAfterSealIsRejected()
    {
        string archive = CreateStagedArchive();
        File.AppendAllText(archive, "changed");

        Assert.False(TryCreate(
            ["--directory-to-zip", archive, "--destination-directory", _applicationDirectory],
            _applicationDirectory,
            UpdaterPath,
            out _));
    }

    private string CreateStagedArchive()
    {
        string archive = GetStagedArchivePath();
        File.WriteAllText(archive, "verified package");
        SealArchive(archive);
        return archive;
    }

    private string GetStagedArchivePath()
    {
        string directory = Path.Combine(_applicationDirectory, ".staging", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "package.cdpipatch");
    }

    private static void SealArchive(string path)
    {
        using FileStream archive = File.OpenRead(path);
        UpdatePackageSeal.Create(path, archive);
    }

    private static bool TryCreate(string[] arguments, string directory, string executable, out UpdateLaunchRequest request) =>
        UpdateLaunchPolicy.TryCreate(arguments, directory, executable, (_, _) => true, out request);
}
