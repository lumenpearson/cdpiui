using System.Security.AccessControl;
using System.Security.Principal;
using CDPIUI.Shared.Pipe.Models;
using CDPIUI.TrayIcon.Helper;

namespace CDPIUI.TrayIcon.Tests;

public sealed class StoreAccessGrantTests : IDisposable
{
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
                rule.FileSystemRights == FileSystemRights.Modify &&
                rule.InheritanceFlags == (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit));
    }

    [Fact]
    public void GrantPreservesExistingChildAclAndAppliesToNewChildren()
    {
        string store = Path.Combine(_root, "Store");
        DirectoryInfo existingChild = Directory.CreateDirectory(Path.Combine(store, "Items"));
        byte[] existingSecurity = existingChild.GetAccessControl().GetSecurityDescriptorBinaryForm();

        StoreAccessGrant.Grant(_root, StoreDirectoryIds.Store, TestTrustee);

        Assert.Equal(existingSecurity, existingChild.GetAccessControl().GetSecurityDescriptorBinaryForm());
        DirectoryInfo newChild = Directory.CreateDirectory(Path.Combine(store, "Cache"));
        Assert.Contains(
            newChild.GetAccessControl().GetAccessRules(false, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>(),
            rule => rule.IdentityReference.Equals(TestTrustee) && rule.AccessControlType == AccessControlType.Allow &&
                (rule.FileSystemRights & FileSystemRights.Modify) == FileSystemRights.Modify);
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
}
