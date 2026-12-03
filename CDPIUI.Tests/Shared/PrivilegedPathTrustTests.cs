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
}
