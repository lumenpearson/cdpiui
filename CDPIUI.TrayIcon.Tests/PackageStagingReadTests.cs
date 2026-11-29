using CDPIUI.TrayIcon.Helper;

namespace CDPIUI.TrayIcon.Tests;

public class PackageStagingReadTests
{
    [Fact]
    public void OpenForInstallerRead_AllowsAnOrdinaryReaderAndReleasesTheFile()
    {
        const string contents = "ordinary staged file fixture";
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, contents);

            using (FileStream heldPackage = PackageStaging.OpenForInstallerRead(path))
            {
                Assert.True(heldPackage.CanRead);
                Assert.False(heldPackage.CanWrite);
                Assert.Equal(contents, File.ReadAllText(path));
                Assert.Throws<IOException>(() =>
                {
                    using FileStream writer = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                });
            }

            using FileStream afterRelease = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            using var reader = new StreamReader(afterRelease);
            Assert.Equal(contents, reader.ReadToEnd());
        }
        finally
        {
            File.Delete(path);
        }
    }
}
