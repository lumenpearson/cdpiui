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

    [Fact]
    public void TryLaunch_ReleasesOnlyTheStagedCopyWhenNoProcessWasReturned()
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

            bool launched = UpdatePackageHandoff.TryLaunch(stage, () => null, path =>
            {
                releaseCount++;
                File.Delete(path);
            });

            Assert.False(launched);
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
    public void TryLaunch_PreservesTheCopyForAReturnedProcess()
    {
        string stage = Path.GetTempFileName();
        try
        {
            File.WriteAllText(stage, "staged");

            Assert.True(UpdatePackageHandoff.TryLaunch(stage, () => new Process(), File.Delete));
            Assert.Equal("staged", File.ReadAllText(stage));
        }
        finally
        {
            File.Delete(stage);
        }
    }

    [Fact]
    public void TryLaunch_PreservesTheCopyWhenTheLaunchOutcomeIsUnknown()
    {
        string stage = Path.GetTempFileName();
        try
        {
            File.WriteAllText(stage, "staged");
            var launchError = new InvalidOperationException("Test launch error");

            var actualError = Assert.Throws<InvalidOperationException>(() =>
            {
                UpdatePackageHandoff.TryLaunch(stage, () => throw launchError, File.Delete);
            });

            Assert.Same(launchError, actualError);
            Assert.Equal("staged", File.ReadAllText(stage));
        }
        finally
        {
            File.Delete(stage);
        }
    }
}
