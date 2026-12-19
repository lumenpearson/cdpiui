using CDPIUI.Shared.Security;

namespace CDPIUI.Tests.Shared;

public class PrivilegedPathTrustTests
{
    private const uint AuthenticatedUsersModify = 0x001301BF;
    private const string VolumeRoot = @"\\?\Volume{439319d5-fd02-4499-b20d-f53b06afcc04}\";
    private const string Disk = @"\Device\HarddiskVolume3";

    [Fact]
    public void StandardVolumeGrantDoesNotAuthorizeChangingTheNextDirectory()
    {
        Assert.True(PrivilegedPathTrust.HasDangerousAccess(AuthenticatedUsersModify, protectsContents: false));
        Assert.True(PrivilegedPathTrust.IsStandardRootGrant(AuthenticatedUsersModify, "S-1-5-11"));
        Assert.False(PrivilegedPathTrust.IsStandardRootGrant(AuthenticatedUsersModify, "S-1-5-32-545"));
        Assert.False(PrivilegedPathTrust.IsStandardRootGrant(AuthenticatedUsersModify, null));
        Assert.False(PrivilegedPathTrust.IsTrustedPrincipal("S-1-5-11"));
    }

    [Theory]
    [InlineData(PrivilegedPathTrust.FileDeleteChild)]
    [InlineData(PrivilegedPathTrust.WriteDac)]
    [InlineData(PrivilegedPathTrust.WriteOwner)]
    [InlineData(0x10000000u)]
    [InlineData(0x40000000u)]
    [InlineData(0x00000200u)]
    public void AdditionalRootRightsCannotUseTheStandardVolumeGrant(uint extra)
    {
        Assert.False(PrivilegedPathTrust.IsStandardRootGrant(AuthenticatedUsersModify | extra, "S-1-5-11"));
    }

    [Fact]
    public void RootRequiresTheActualVolumeAndItsRegisteredDriveLetter()
    {
        const string paths = "C:\\\0D:\\mount\\\0\0";
        Assert.True(PrivilegedPathTrust.MatchesVolumeRoot(@"C:\", VolumeRoot, "NTFS", Disk, Disk, paths));
        Assert.False(PrivilegedPathTrust.MatchesVolumeRoot(@"C:\", VolumeRoot + @"child\", "NTFS", Disk, Disk, paths));
        Assert.False(PrivilegedPathTrust.MatchesVolumeRoot(@"C:\", VolumeRoot, "ReFS", Disk, Disk, paths));
        Assert.False(PrivilegedPathTrust.MatchesVolumeRoot(@"C:\", VolumeRoot, "NTFS", @"\??\D:\", Disk, paths));
        Assert.False(PrivilegedPathTrust.MatchesVolumeRoot(@"C:\", VolumeRoot, "NTFS", Disk, Disk + "1", paths));
        Assert.False(PrivilegedPathTrust.MatchesVolumeRoot(@"D:\", VolumeRoot, "NTFS", Disk, Disk, paths));
        Assert.False(PrivilegedPathTrust.MatchesVolumeRoot(@"C:\", VolumeRoot, "NTFS", "", "", paths));
        Assert.False(PrivilegedPathTrust.MatchesVolumeRoot(@"C:\", VolumeRoot, "NTFS", Disk, Disk, "C:\\\0"));
    }

    [Fact]
    public void DesktopWritableApplicationTreeIsRejected()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string directory = Path.Combine(Path.GetTempPath(), "cdpiui-privileged-path-tests", Guid.NewGuid().ToString("N"));
        string program = Path.Combine(directory, "program.exe");
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(program, "desktop-writable fixture");

            Assert.False(PrivilegedPathTrust.IsProtectedApplicationDirectory(directory, program));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void LocalAbsolutePathIsPreserved()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string path = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        Assert.True(PrivilegedPathTrust.TryNormalizeLocalPath(path, out string normalized));
        Assert.Equal(path, normalized);
    }

    [Fact]
    public void RelativePathIsRejectedWithoutResolvingAgainstWorkingDirectory()
    {
        Assert.False(PrivilegedPathTrust.TryNormalizeLocalPath("application", out _));
    }

    [Theory]
    [InlineData(PrivilegedPathTrust.FileWriteData)]
    [InlineData(PrivilegedPathTrust.FileAppendData)]
    [InlineData(PrivilegedPathTrust.FileWriteExtendedAttributes)]
    [InlineData(PrivilegedPathTrust.FileDeleteChild)]
    [InlineData(PrivilegedPathTrust.FileWriteAttributes)]
    [InlineData(PrivilegedPathTrust.Delete)]
    [InlineData(PrivilegedPathTrust.WriteDac)]
    [InlineData(PrivilegedPathTrust.WriteOwner)]
    public void ApplicationMutationRightIsDangerous(uint grantedAccess)
    {
        Assert.True(PrivilegedPathTrust.HasDangerousAccess(grantedAccess, protectsContents: true));
    }

    [Theory]
    [InlineData(PrivilegedPathTrust.FileDeleteChild)]
    [InlineData(PrivilegedPathTrust.FileWriteAttributes)]
    [InlineData(PrivilegedPathTrust.Delete)]
    [InlineData(PrivilegedPathTrust.WriteDac)]
    [InlineData(PrivilegedPathTrust.WriteOwner)]
    public void AncestorReplacementRightIsDangerous(uint grantedAccess)
    {
        Assert.True(PrivilegedPathTrust.HasDangerousAccess(grantedAccess, protectsContents: false));
    }

    [Fact]
    public void ReadAndExecuteRightsAreAllowed()
    {
        const uint readAndExecute = 0x001200A9;

        Assert.False(PrivilegedPathTrust.HasDangerousAccess(readAndExecute, protectsContents: true));
    }

    [Theory]
    [InlineData(PrivilegedPathTrust.FileWriteData)]
    [InlineData(PrivilegedPathTrust.FileAppendData)]
    public void AncestorSiblingCreationIsAllowed(uint grantedAccess)
    {
        Assert.False(PrivilegedPathTrust.HasDangerousAccess(grantedAccess, protectsContents: false));
    }

    [Theory]
    [InlineData("S-1-5-18", true)]
    [InlineData("S-1-5-32-544", true)]
    [InlineData("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464", true)]
    [InlineData("S-1-5-32-545", false)]
    [InlineData("S-1-5-11", false)]
    [InlineData("S-1-5-21-555-555-555-1001", false)]
    public void OnlySystemAdministrationPrincipalsAreTrusted(string sid, bool trusted)
    {
        Assert.Equal(trusted, PrivilegedPathTrust.IsTrustedPrincipal(sid));
    }

}
