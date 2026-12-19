using System.Security.Cryptography;

namespace CDPIUI.TrayIcon.Helper;

internal enum StoreInstallerVerification
{
    Approved,
    NoPolicy,
    FileMismatch,
    SignatureUnavailable,
    PublisherMismatch,
}

internal sealed record StoreInstallerApproval(string FileSha256, string SignerDerSha256);

internal sealed class StoreInstallerPublisherPolicy(StoreInstallerApproval[] approvals)
{
    // ProxiFyre ASPEWK002. Issue #326 records the vetted bytes and publisher certificate for each package.
    private static readonly StoreInstallerPublisherPolicy WindowsPacketFilter = new([
        new("cc41c7c9a7a03bd83cd39e1a1a0e5b9256a11d1a31c21809dcae8a5dd6658c27",
            "a09f01679b590ef637341dc874fb846581caecff0571036493ac42f4ff9ce335"),
    ]);

    private static readonly StoreInstallerPublisherPolicy VisualCppRedistributable = new([
        new("cc0ff0eb1dc3f5188ae6300faef32bf5beeba4bdd6e8e445a9184072096b713b",
            "e4ab39116a7dc57d073164eb1c840b1fb8334a8c920b92efafea19112dce643b"),
    ]);

    internal StoreInstallerVerification Verify(Stream package, Func<string?> readVerifiedSigner)
    {
        package.Position = 0;
        string fileSha256 = Convert.ToHexString(SHA256.HashData(package));
        package.Position = 0;
        var matches = approvals.Where(approval => string.Equals(
            fileSha256, approval.FileSha256, StringComparison.OrdinalIgnoreCase));
        if (!matches.Any())
            return StoreInstallerVerification.FileMismatch;

        string? signerDerSha256 = readVerifiedSigner();
        if (signerDerSha256 == null)
            return StoreInstallerVerification.SignatureUnavailable;

        return matches.Any(approval => string.Equals(
            signerDerSha256, approval.SignerDerSha256, StringComparison.OrdinalIgnoreCase))
            ? StoreInstallerVerification.Approved
            : StoreInstallerVerification.PublisherMismatch;
    }

    // The caller already checked the path against the same app data roots and rejected reparse points.
    internal static StoreInstallerPublisherPolicy? FindPolicy(string sourcePath, IEnumerable<string?> appDataRoots)
    {
        string fullPath = Path.GetFullPath(sourcePath);
        foreach (string? root in appDataRoots)
        {
            if (string.IsNullOrEmpty(root))
                continue;

            string itemRoot = Path.GetFullPath(Path.Combine(root, "Store", "Items")) + Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(itemRoot, StringComparison.OrdinalIgnoreCase))
                continue;

            int itemIdEnd = fullPath.IndexOf(Path.DirectorySeparatorChar, itemRoot.Length);
            if (itemIdEnd < 0 || !fullPath.AsSpan(itemRoot.Length, itemIdEnd - itemRoot.Length)
                    .Equals("ASPEWK002", StringComparison.OrdinalIgnoreCase))
                continue;

            return Path.GetExtension(fullPath).ToLowerInvariant() switch
            {
                ".msi" => WindowsPacketFilter,
                ".exe" => VisualCppRedistributable,
                _ => null,
            };
        }

        return null;
    }
}
