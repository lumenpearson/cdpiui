using System.Security.Cryptography;
using CDPIUI.TrayIcon.Helper;

namespace CDPIUI.TrayIcon.Tests;

public class StoreInstallerPublisherPolicyTests
{
    [Theory]
    [InlineData("ASPEWK002", "package.msi")]
    [InlineData("aspewk002", "package.EXE")]
    public void FindsPolicyForStoreItemAndPackageKind(string itemId, string fileName)
    {
        string root = Path.GetTempPath();
        string path = Path.Combine(root, "Store", "Items", itemId, "packages", fileName);

        Assert.NotNull(StoreInstallerPublisherPolicy.FindPolicy(path, [root]));
    }

    [Theory]
    [InlineData("Store/Items/OTHER/package.msi")]
    [InlineData("Store/Items/ASPEWK002/package.zip")]
    [InlineData("Store/Items/ASPEWK002.msi")]
    [InlineData("Store/Cache/ASPEWK002/package.msi")]
    public void FindsNoPolicyOutsideKnownStoreItemAndPackageKind(string relativePath)
    {
        string root = Path.GetTempPath();
        string path = Path.Combine(root, relativePath);

        Assert.Null(StoreInstallerPublisherPolicy.FindPolicy(path, [root]));
    }

    [Fact]
    public void ApprovesTheExpectedBytesAndVerifiedPublisher()
    {
        byte[] contents = "ordinary package fixture"u8.ToArray();
        string fileHash = Convert.ToHexString(SHA256.HashData(contents));
        string signerHash = Convert.ToHexString(SHA256.HashData("approved certificate fixture"u8));
        using var package = new MemoryStream(contents);
        var policy = new StoreInstallerPublisherPolicy([new(fileHash.ToLowerInvariant(), signerHash.ToLowerInvariant())]);

        Assert.Equal(StoreInstallerVerification.Approved, policy.Verify(package, () =>
        {
            Assert.Equal(0L, package.Position);
            return signerHash;
        }));
    }

    [Fact]
    public void RejectsDifferentBytesBeforeCallingTheVerifier()
    {
        var policy = new StoreInstallerPublisherPolicy([new(new string('A', 64), new string('B', 64))]);
        using var package = new MemoryStream("ordinary package fixture"u8.ToArray());

        Assert.Equal(StoreInstallerVerification.FileMismatch, policy.Verify(package, () =>
            throw new InvalidOperationException("The verifier must not be called for a different file.")));
    }

    [Theory]
    [InlineData(null, nameof(StoreInstallerVerification.SignatureUnavailable))]
    [InlineData("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF", nameof(StoreInstallerVerification.PublisherMismatch))]
    public void RejectsAnUnavailableOrDifferentVerifiedPublisher(string? returnedSigner, string expected)
    {
        byte[] contents = "ordinary package fixture"u8.ToArray();
        var policy = new StoreInstallerPublisherPolicy([new(Convert.ToHexString(SHA256.HashData(contents)), new string('B', 64))]);
        using var package = new MemoryStream(contents);

        Assert.Equal(expected, policy.Verify(package, () => returnedSigner).ToString());
    }

    [Fact]
    public void KeepsEachArtifactAndPublisherPairedDuringRotation()
    {
        byte[] activeContents = "active package fixture"u8.ToArray();
        byte[] replacementContents = "replacement package fixture"u8.ToArray();
        string activeSigner = new string('A', 64);
        string replacementSigner = new string('B', 64);
        var policy = new StoreInstallerPublisherPolicy([
            new(Convert.ToHexString(SHA256.HashData(activeContents)), activeSigner),
            new(Convert.ToHexString(SHA256.HashData(replacementContents)), replacementSigner),
        ]);
        using var active = new MemoryStream(activeContents);
        using var replacement = new MemoryStream(replacementContents);

        Assert.Equal(StoreInstallerVerification.Approved, policy.Verify(active, () => activeSigner));
        Assert.Equal(StoreInstallerVerification.Approved, policy.Verify(replacement, () => replacementSigner));
        Assert.Equal(StoreInstallerVerification.PublisherMismatch, policy.Verify(active, () => replacementSigner));
    }
}
