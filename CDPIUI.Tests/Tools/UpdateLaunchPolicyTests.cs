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

        Assert.True(UpdateLaunchPolicy.TryCreate(
            arguments,
            _applicationDirectory,
            UpdaterPath,
            out UpdateLaunchRequest request));
        Assert.Equal(Path.GetFullPath(archive), request.ArchivePath);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_applicationDirectory)), request.DestinationPath);
        Assert.False(UpdateLaunchPolicy.TryCreate(arguments, _applicationDirectory, UpdaterPath, out _));
    }

    [Fact]
    public void UserSelectedArchiveIsRejected()
    {
        string archive = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.cdpipatch");
        File.WriteAllText(archive, "untrusted");
        try
        {
            Assert.False(UpdateLaunchPolicy.TryCreate(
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

        Assert.False(UpdateLaunchPolicy.TryCreate(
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

        Assert.False(UpdateLaunchPolicy.TryCreate(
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
            UpdatePackageSeal.Create(archive);

            Assert.False(UpdateLaunchPolicy.TryCreate(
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

        Assert.False(UpdateLaunchPolicy.TryCreate(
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

        Assert.False(UpdateLaunchPolicy.TryCreate(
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

        Assert.False(UpdateLaunchPolicy.TryCreate(
            ["--directory-to-zip", archive, "--destination-directory", _applicationDirectory],
            _applicationDirectory,
            UpdaterPath,
            out _));
    }

    private string CreateStagedArchive()
    {
        string directory = Path.Combine(_applicationDirectory, ".staging", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string archive = Path.Combine(directory, "package.cdpipatch");
        File.WriteAllText(archive, "verified package");
        UpdatePackageSeal.Create(archive);
        return archive;
    }
}
