using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using CDPIUI.Shared.Pipe.Models;
using CDPIUI.TrayIcon.Helper;
using Microsoft.Win32.SafeHandles;

namespace CDPIUI.TrayIcon.Tests;

public sealed class StoreAccessGrantTests : IDisposable
{
    private const uint ReadControl = 0x00020000;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const int StatusBufferTooSmall = unchecked((int)0xc0000023);

    private static readonly SecurityIdentifier TestTrustee = new("S-1-5-21-275091429-804638562-1343772083-1001");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cdpiui-store-access-" + Guid.NewGuid().ToString("N"));
    private readonly string _outside = Path.Combine(Path.GetTempPath(), "cdpiui-store-outside-" + Guid.NewGuid().ToString("N"));

    public StoreAccessGrantTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
    }

    [Fact]
    public void RejectsLinkedStoreRootWithoutChangingItsTarget()
    {
        byte[] originalSecurity = new DirectoryInfo(_outside).GetAccessControl().GetSecurityDescriptorBinaryForm();
        Directory.CreateSymbolicLink(Path.Combine(_root, "Store"), _outside);

        Assert.Throws<UnauthorizedAccessException>(() =>
            StoreAccessGrant.Grant(_root, StoreDirectoryIds.Store, CurrentUser()));

        Assert.Empty(Directory.EnumerateFileSystemEntries(_outside));
        Assert.Equal(originalSecurity,
            new DirectoryInfo(_outside).GetAccessControl().GetSecurityDescriptorBinaryForm());
    }

    [Fact]
    public void RejectsLinkedDescendantWithoutCreatingThroughIt()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Store"));
        Directory.CreateSymbolicLink(Path.Combine(_root, "Store", "Cache"), _outside);

        Assert.Throws<UnauthorizedAccessException>(() =>
            StoreAccessGrant.Grant(_root, StoreDirectoryIds.LocalCache, CurrentUser()));

        Assert.False(Directory.Exists(Path.Combine(_outside, "Local")));
    }

    [Theory]
    [InlineData(StoreDirectoryIds.Store)]
    [InlineData(StoreDirectoryIds.Items)]
    [InlineData(StoreDirectoryIds.LocalCache)]
    [InlineData(StoreDirectoryIds.RepoCache)]
    public void CreatesOnlyTheRequestedOrdinaryDirectory(StoreDirectoryIds directory)
    {
        StoreAccessGrant.Grant(_root, directory, TestTrustee);

        string target = directory switch
        {
            StoreDirectoryIds.Store => Path.Combine(_root, "Store"),
            StoreDirectoryIds.Items => Path.Combine(_root, "Store", "Items"),
            StoreDirectoryIds.LocalCache => Path.Combine(_root, "Store", "Cache", "Local"),
            StoreDirectoryIds.RepoCache => Path.Combine(_root, "Store", "Cache", "Repo"),
            _ => throw new ArgumentOutOfRangeException(nameof(directory)),
        };

        Assert.True(Directory.Exists(target));
        Assert.Contains(
            new DirectoryInfo(target).GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier))
                .OfType<FileSystemAccessRule>(),
            rule => rule.IdentityReference.Equals(TestTrustee) && rule.AccessControlType == AccessControlType.Allow &&
                rule.FileSystemRights == (FileSystemRights.Modify | FileSystemRights.Synchronize) &&
                rule.InheritanceFlags == (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit));
    }

    [Fact]
    public void GrantAllowsOrdinaryFileAccess()
    {
        string target = Path.Combine(_root, "Store");
        DirectoryInfo directory = Directory.CreateDirectory(target);
        SecurityIdentifier user = CurrentUser();
        var access = new DirectorySecurity();
        access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        access.AddAccessRule(new FileSystemAccessRule(user,
            FileSystemRights.ListDirectory | FileSystemRights.ReadAttributes |
            FileSystemRights.ReadPermissions | FileSystemRights.ChangePermissions,
            AccessControlType.Allow));
        directory.SetAccessControl(access);
        try
        {
            StoreAccessGrant.Grant(_root, StoreDirectoryIds.Store, user);

            Assert.True(directory.GetAccessControl().AreAccessRulesProtected);
            string item = Path.Combine(target, "item.txt");
            File.WriteAllText(item, "ordinary Store data");
            Assert.Equal("ordinary Store data", File.ReadAllText(item));
            File.Delete(item);
        }
        finally
        {
            access.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
            directory.SetAccessControl(access);
        }
    }

    [Theory]
    [InlineData("Profile", "Profile")]
    [InlineData("Profile", "Profile/CDPIUI")]
    [InlineData("Profile/CDPIUI", "Profile")]
    [InlineData("Profile/CDPIUI", "PROFILE/cdPiui")]
    public void RejectsOverlappingInstalledDirectoryBeforeCreatingStore(string root, string msiDirectory)
    {
        string dataRoot = Directory.CreateDirectory(Path.Combine(_root, root)).FullName;
        string protectedRoot = Directory.CreateDirectory(Path.Combine(_root, msiDirectory)).FullName;

        Assert.Throws<UnauthorizedAccessException>(() =>
            StoreAccessGrant.Grant(dataRoot, StoreDirectoryIds.Items, TestTrustee, protectedRoot));

        Assert.False(Directory.Exists(Path.Combine(dataRoot, "Store")));
    }

    [Fact]
    public void AllowsProfileRootSeparateFromInstalledDirectory()
    {
        string profile = Directory.CreateDirectory(Path.Combine(_root, "CDPIUI-Profile")).FullName;
        string installation = Directory.CreateDirectory(Path.Combine(_root, "CDPIUI")).FullName;

        StoreAccessGrant.Grant(profile, StoreDirectoryIds.Items, TestTrustee, installation);

        Assert.True(Directory.Exists(Path.Combine(profile, "Store", "Items")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(installation));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GrantPreservesExistingChildAclAndAppliesToNewChildren(bool protectedChild)
    {
        string store = Path.Combine(_root, "Store");
        DirectoryInfo existingChild = Directory.CreateDirectory(Path.Combine(store, "Items"));
        if (protectedChild)
        {
            DirectorySecurity childSecurity = existingChild.GetAccessControl();
            childSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
            existingChild.SetAccessControl(childSecurity);
        }

        // Read the on-object security descriptor directly from the same directory handle.
        // DirectoryInfo.GetAccessControl reads through Win32 by name and serializes the result again.
        using SafeFileHandle childHandle = CreateFileW(existingChild.FullName, ReadControl,
            FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, FileFlagBackupSemantics, IntPtr.Zero);
        Assert.False(childHandle.IsInvalid, $"Cannot open the fixture directory (Windows error {Marshal.GetLastWin32Error()}).");
        byte[] existingSecurity = ReadSecurityDescriptor(childHandle);
        Assert.Equal(protectedChild, new RawSecurityDescriptor(existingSecurity, 0).ControlFlags
            .HasFlag(ControlFlags.DiscretionaryAclProtected));

        StoreAccessGrant.Grant(_root, StoreDirectoryIds.Store, TestTrustee);

        Assert.Equal(existingSecurity, ReadSecurityDescriptor(childHandle));
        DirectoryInfo newChild = Directory.CreateDirectory(Path.Combine(store, "Cache"));
        // The child is created with default security. Its test SID can only come from the parent grant.
        Assert.Contains(
            newChild.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>(),
            rule => rule.IdentityReference.Equals(TestTrustee) && rule.AccessControlType == AccessControlType.Allow &&
                rule.FileSystemRights.HasFlag(FileSystemRights.Modify | FileSystemRights.Synchronize));
    }

    public void Dispose()
    {
        DeleteLink(Path.Combine(_root, "Store", "Cache"));
        DeleteLink(Path.Combine(_root, "Store"));
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
        if (Directory.Exists(_outside))
            Directory.Delete(_outside, true);
    }

    private static SecurityIdentifier CurrentUser() =>
        WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("The test user has no SID.");

    private static void DeleteLink(string path)
    {
        if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            Directory.Delete(path);
    }

    private static byte[] ReadSecurityDescriptor(SafeFileHandle handle)
    {
        const SecurityInfos sections = SecurityInfos.Owner | SecurityInfos.Group | SecurityInfos.DiscretionaryAcl;
        int status = NtQuerySecurityObject(handle, sections, null, 0, out uint length);
        Assert.Equal(StatusBufferTooSmall, status);
        byte[] descriptor = new byte[checked((int)length)];
        status = NtQuerySecurityObject(handle, sections, descriptor, length, out _);
        Assert.Equal(0, status);
        return descriptor;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr securityAttributes, FileMode disposition, uint flags, IntPtr template);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQuerySecurityObject(SafeFileHandle handle, SecurityInfos information,
        [Out] byte[]? descriptor, uint length, out uint lengthNeeded);
}
