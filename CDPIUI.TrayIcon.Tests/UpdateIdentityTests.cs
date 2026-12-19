using System.Runtime.InteropServices;
using CDPIUI.Shared.Security;
using CDPIUI.TrayIcon.Helper;

namespace CDPIUI.TrayIcon.Tests;

public sealed class UpdateIdentityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cdpiui-roles-").FullName;

    [Theory]
    [InlineData("Update.exe", true)]
    [InlineData("_Update.exe", true)]
    [InlineData("Update.exe", false)]
    public void DirectRoleChecksTheSelectedFileBeforeLaunch(string tool, bool sameFile)
    {
        var (installation, selected) = CreateFixture(tool, sameFile);
        var launches = new List<string>();
        using ExecutableLease lease = ExecutableLease.Open(selected);
        Assert.True(lease.Holds(selected));

        if (ExecutableTrust.IsComponentNameAllowed(selected, installation) &&
            ExecutableTrust.IsComponentIdentityAllowed(selected, installation, lease))
            launches.Add(selected);

        if (sameFile)
            Assert.Empty(launches);
        else
            Assert.Equal(selected, Assert.Single(launches));
    }

    [Theory]
    [InlineData("Update.exe", "ordinary", true)]
    [InlineData("_Update.exe", "ordinary.exe", true)]
    [InlineData("Update.exe", "ordinary", false)]
    public async Task GoodCheckChecksTheResolvedChildWhileItsFolderIsHeld(
        string tool, string program, bool sameFile)
    {
        var (installation, selected) = CreateFixture(tool, sameFile);
        string folder = Path.GetDirectoryName(selected)!;
        string checker = Directory.CreateDirectory(Path.Combine(_root, "checker")).FullName;
        File.WriteAllText(Path.Combine(checker, "config.ini"),
            $"[Zapret]\nZapretFolder=\"{folder}\"\nZapretExecutableName=\"{program}\"\n");
        using var checkerLease = ExecutableLease.CreateEmpty();
        var launches = new List<string>();

        int approvals = 0;
        List<ExecutableLease>? children = await ExecutableTrust.AcquireGoodCheckChildrenAsync(
            checkerLease, Path.Combine(checker, "goodcheck.exe"), string.Empty, installation,
            (path, _) => ExecutableLease.OpenFolder(path),
            lease =>
            {
                Assert.True(lease.Holds(selected));
                approvals++;
                return Task.FromResult(true);
            });

        if (children != null)
        {
            using ExecutableLease child = Assert.Single(children);
            Assert.True(child.Holds(selected));
            launches.Add(selected);
        }

        Assert.Equal(sameFile ? 0 : 1, approvals);
        if (sameFile)
        {
            Assert.Empty(launches);
            // The refused folder must not leave the selected file locked.
            using var writable = File.Open(selected, FileMode.Open, FileAccess.Write, FileShare.None);
        }
        else
        {
            Assert.Equal(selected, Assert.Single(launches));
        }
    }

    [Fact]
    public void ProtectedFolderStillRequiresAKnownProgramIdentity()
    {
        var (installation, selected) = CreateFixture("Update.exe", sameFile: true);
        using var protectedFolder = ExecutableLease.CreateEmpty();
        Assert.False(ExecutableTrust.IsComponentIdentityAllowed(selected, installation, protectedFolder));
        File.Delete(selected);
        Assert.False(ExecutableTrust.IsComponentIdentityAllowed(selected, installation, protectedFolder));
    }

    // The test uses inert text files, never a real updater or a running component.
    private (string Installation, string Selected) CreateFixture(string tool, bool sameFile)
    {
        string installation = Directory.CreateDirectory(Path.Combine(_root, "installation")).FullName;
        string component = Directory.CreateDirectory(Path.Combine(_root, "component")).FullName;
        string updater = Path.Combine(installation, tool);
        string selected = Path.Combine(component, "ordinary.exe");
        File.WriteAllText(updater, "ordinary fixture bytes");
        if (sameFile)
        {
            if (!CreateHardLink(selected, updater, IntPtr.Zero))
                throw new IOException("Cannot create the fixture link.", Marshal.GetHRForLastWin32Error());
        }
        else
        {
            File.Copy(updater, selected);
        }
        return (installation, selected);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string linkPath, string targetPath, IntPtr attributes);

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
