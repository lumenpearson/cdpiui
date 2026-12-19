using System.Diagnostics;
using CDPIUI.TrayIcon.Helper;

namespace CDPIUI.TrayIcon.Tests;

public class UpdatePackageHandoffTests
{
    [Fact]
    public void WritableGuiCannotSelectTheSignedDependencySuffix()
    {
        string directory = Directory.CreateTempSubdirectory("cdpiui-version-source-").FullName;
        try
        {
            // Only inspect the version resource of this test assembly. Do not start a program.
            File.Copy(typeof(UpdatePackageHandoffTests).Assembly.Location, Path.Combine(directory, "CDPIUI.exe"));
            Assert.Throws<UnauthorizedAccessException>(() => PackageStaging.ReadInstalledVersion(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("Setup.MSI")]
    [InlineData("update.cdpipatch")]
    public async Task TryLaunch_KeepsTheSelectedBytesReadOnlyAtLaunch(string name)
    {
        var root = Directory.CreateTempSubdirectory("update-handoff-");
        string directory = root.CreateSubdirectory("stage").FullName;
        string stage = Path.Combine(directory, name);
        string original = Path.Combine(root.FullName, name);
        try
        {
            File.WriteAllText(original, "selected");
            File.Copy(original, stage);
            bool verified = false;
            bool launched = await UpdatePackageHandoff.TryLaunchVerifiedAsync(stage, async path =>
            {
                Assert.Equal(stage, path);
                AssertHeld(path);
                await Task.Yield();
                File.WriteAllText(original, "changed");
                AssertHeld(path);
                verified = true;
                return true;
            }, path =>
            {
                Assert.True(verified);
                Assert.Equal(stage, path);
                AssertHeld(path);
                Assert.Throws<IOException>(() => Directory.Move(directory, Path.Combine(root.FullName, "moved")));
                return new Process();
            }, File.Delete);

            Assert.True(launched);
            Assert.Equal("changed", File.ReadAllText(original));
            using var exclusive = File.Open(stage, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static void AssertHeld(string stage)
    {
        Assert.Equal("selected", File.ReadAllText(stage));
        var error = Assert.Throws<IOException>(() =>
            File.Open(stage, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete).Dispose());
        Assert.Equal(32, error.HResult & 0xffff);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryLaunch_ReleasesOnlyTheStagedCopyAfterRefusalOrNoProcess(bool verified)
    {
        string source = Path.GetTempFileName();
        string stage = Path.GetTempFileName();
        string other = Path.GetTempFileName();
        try
        {
            File.WriteAllText(source, "original");
            File.WriteAllText(stage, "staged");
            File.WriteAllText(other, "unrelated");
            int releaseCount = 0;

            int launches = 0;
            bool launched = await UpdatePackageHandoff.TryLaunchVerifiedAsync(stage, _ => Task.FromResult(verified), _ =>
            {
                launches++;
                return null;
            }, path =>
            {
                releaseCount++;
                Assert.Equal(stage, path);
                File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
                File.Delete(path);
            });

            Assert.False(launched);
            Assert.Equal(verified ? 1 : 0, launches);
            Assert.Equal(1, releaseCount);
            Assert.False(File.Exists(stage));
            Assert.Equal("original", File.ReadAllText(source));
            Assert.Equal("unrelated", File.ReadAllText(other));
        }
        finally
        {
            File.Delete(stage);
            File.Delete(source);
            File.Delete(other);
        }
    }

    [Fact]
    public async Task TryLaunch_PreservesTheCopyForAReturnedProcess()
    {
        string stage = Path.GetTempFileName();
        try
        {
            File.WriteAllText(stage, "staged");

            Assert.True(await UpdatePackageHandoff.TryLaunchVerifiedAsync(
                stage, _ => Task.FromResult(true), _ => new Process(), File.Delete));
            Assert.Equal("staged", File.ReadAllText(stage));
        }
        finally
        {
            File.Delete(stage);
        }
    }

    [Fact]
    public async Task TryLaunch_PreservesTheCopyWhenTheLaunchOutcomeIsUnknown()
    {
        string stage = Path.GetTempFileName();
        try
        {
            File.WriteAllText(stage, "staged");
            var launchError = new InvalidOperationException("Test launch error");

            var actualError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                UpdatePackageHandoff.TryLaunchVerifiedAsync(
                    stage, _ => Task.FromResult(true), _ => throw launchError, File.Delete));

            Assert.Same(launchError, actualError);
            Assert.Equal("staged", File.ReadAllText(stage));
        }
        finally
        {
            File.Delete(stage);
        }
    }

    [Fact]
    public async Task TryLaunch_ClosesTheInputBeforeReleasingAFailedVerification()
    {
        string stage = Path.GetTempFileName();
        try
        {
            var failure = new InvalidDataException("Test verification failure");
            var actual = await Assert.ThrowsAsync<InvalidDataException>(() =>
                UpdatePackageHandoff.TryLaunchVerifiedAsync(stage, _ => Task.FromException<bool>(failure),
                    _ => throw new InvalidOperationException("Unexpected launch"), File.Delete));

            Assert.Same(failure, actual);
            Assert.False(File.Exists(stage));
        }
        finally
        {
            File.Delete(stage);
        }
    }

    [Fact]
    public async Task TryLaunch_DoesNotVerifyLaunchOrRemoveAnUnavailableInput()
    {
        string stage = Path.GetTempFileName();
        try
        {
            using var busy = File.Open(stage, FileMode.Open, FileAccess.Write, FileShare.None);
            await Assert.ThrowsAsync<IOException>(() => UpdatePackageHandoff.TryLaunchVerifiedAsync(
                stage, _ => throw new InvalidOperationException("Unexpected verification"),
                _ => throw new InvalidOperationException("Unexpected launch"),
                _ => throw new InvalidOperationException("Unexpected release")));
            Assert.True(File.Exists(stage));
        }
        finally
        {
            File.Delete(stage);
        }
    }
}
