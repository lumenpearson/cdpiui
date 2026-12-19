using CDPIUI.Shared.Security;

namespace CDPIUI.Tests.Shared;

public class PrivilegedPathTrustTests
{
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
