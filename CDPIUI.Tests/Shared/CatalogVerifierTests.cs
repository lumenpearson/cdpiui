using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using CDPIUI.Core.Store;
using CDPIUI.Core.Store.Queue;
using CDPIUI.Core.System;
using CDPIUI.Shared.Security;

namespace CDPIUI.Tests.Shared;

public class CatalogVerifierTests
{
    // Signer of the catalogs in the published application patches (CN=Storik4).
    private const string ReleaseThumbprint = "03AB9EBCE1C2A66BE3974FD17AB90E0ECCDB2909";

    private static byte[] ReleaseCatalog() =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", "release-catalog.cat"));

    [Fact]
    public void ReleaseCatalogSignedByTrustedCertificatePasses()
    {
        Assert.Equal(CatalogVerification.Success, CatalogVerifier.VerifySignature(ReleaseCatalog(), [ReleaseThumbprint]));
    }

    [Fact]
    public void ThumbprintFormattingIsIgnored()
    {
        Assert.Equal(CatalogVerification.Success,
            CatalogVerifier.VerifySignature(ReleaseCatalog(), ["03 ab 9e bc e1 c2 a6 6b e3 97 4f d1 7a b9 0e 0e cc db 29 09"]));
    }

    [Fact]
    public void ReleaseCatalogWithUnknownThumbprintFails()
    {
        Assert.Equal(CatalogVerification.NotTrustedSignature,
            CatalogVerifier.VerifySignature(ReleaseCatalog(), ["0000000000000000000000000000000000000000"]));
    }

    [Fact]
    public async Task SignatureCheckHoldsTheCatalogForReading()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string directory = Directory.CreateTempSubdirectory("cdpiui-catalog").FullName;
        string catalog = Path.Combine(directory, "catalog.cat");
        try
        {
            byte[] bytes = ReleaseCatalog();
            File.WriteAllBytes(catalog, bytes);

            IEnumerable<string> UnknownSigner()
            {
                using (var reader = File.OpenRead(catalog))
                    Assert.Equal(bytes.LongLength, reader.Length);
                Assert.ThrowsAny<IOException>(() =>
                {
                    using var writer = File.Open(catalog, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                });
                yield return "0000000000000000000000000000000000000000";
            }

            Assert.Equal(CatalogVerification.NotTrustedSignature,
                await CatalogVerifier.VerifyAsync(catalog, directory, UnknownSigner()));
            using var released = File.Open(catalog, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.Equal(bytes.LongLength, released.Length);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ModifiedCatalogContentFails()
    {
        var cms = new SignedCms();
        cms.Decode(ReleaseCatalog());
        byte[] content = (byte[])cms.ContentInfo.Content.Clone();

        // Change one byte of the signed content and keep the original signature and certificate.
        byte[] catalog = ReleaseCatalog();
        int index = IndexOf(catalog, content);
        Assert.True(index > 0);
        catalog[index + content.Length / 2] ^= 0xFF;

        Assert.Equal(CatalogVerification.NotTrustedSignature, CatalogVerifier.VerifySignature(catalog, [ReleaseThumbprint]));
    }

    [Fact]
    public void CatalogSignedByAnotherKeyWithEmbeddedTrustedCertificateFails()
    {
        var release = new SignedCms();
        release.Decode(ReleaseCatalog());
        X509Certificate2 trusted = release.Certificates[0];

        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Storik4", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 attacker = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        var forged = new SignedCms(release.ContentInfo, false);
        forged.ComputeSignature(new CmsSigner(attacker));
        forged.Certificates.Add(trusted);

        Assert.Equal(CatalogVerification.NotTrustedSignature,
            CatalogVerifier.VerifySignature(forged.Encode(), [ReleaseThumbprint]));
    }

    [Fact]
    public void UnsignedDataFails()
    {
        Assert.Equal(CatalogVerification.NoSignature, CatalogVerifier.VerifySignature([1, 2, 3], [ReleaseThumbprint]));
    }

    [Fact]
    public async Task SignedReleaseFormatCatalogMatchesTheOrdinaryFilesHeldForPublication()
    {
        if (!OperatingSystem.IsWindows())
            return;

        DirectoryInfo scratch = Directory.CreateTempSubdirectory("cdpiui-held-catalog-");
        try
        {
            DirectoryInfo directory = scratch.CreateSubdirectory("selected");
            string catalog = Path.Combine(directory.FullName, "catalog.cat");
            string manifest = Path.Combine(directory.FullName, "init.json");
            File.WriteAllText(manifest, """{"StoreId":"ITEM01","Name":"Previewed settings","Version":"1.0"}""");
            string settings = Path.Combine(directory.FullName, "settings[1].txt");
            string empty = Path.Combine(directory.FullName, "empty.txt");
            string nested = directory.CreateSubdirectory("nested").FullName;
            string assembly = Path.Combine(nested, "fixture.dll");
            File.WriteAllText(settings, "ordinary settings");
            File.WriteAllBytes(empty, []);
            File.Copy(typeof(CatalogVerifierTests).Assembly.Location, assembly);

            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-Command");
            start.ArgumentList.Add("$ErrorActionPreference='Stop'; " +
                "Import-Module ($PSHOME + '\\Modules\\Microsoft.PowerShell.Security\\Microsoft.PowerShell.Security.psd1'); " +
                "Microsoft.PowerShell.Security\\New-FileCatalog -Path $env:CDPIUI_FIXTURE_SOURCE " +
                "-CatalogFilePath $env:CDPIUI_FIXTURE_CATALOG -CatalogVersion 2.0 | Out-Null");
            start.Environment["PSModulePath"] = Path.Combine(Path.GetDirectoryName(start.FileName)!, "Modules");
            start.Environment["CDPIUI_FIXTURE_SOURCE"] = directory.FullName;
            start.Environment["CDPIUI_FIXTURE_CATALOG"] = catalog;
            using var process = Process.Start(start)!;
            Task<string> errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(process.ExitCode == 0, await errors);

            var unsigned = new SignedCms();
            unsigned.Decode(File.ReadAllBytes(catalog));
            using RSA key = RSA.Create(2048);
            var request = new CertificateRequest("CN=CDPIUI catalog fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
            var signed = new SignedCms(unsigned.ContentInfo, detached: false);
            signed.ComputeSignature(new CmsSigner(certificate));
            File.WriteAllBytes(catalog, signed.Encode());
            Assert.Equal(CatalogVerification.Success,
                await CatalogVerifier.VerifyAsync(catalog, directory.FullName, [certificate.Thumbprint]));

            string snapshotPath = Path.Combine(scratch.FullName, "selected.snapshot");
            VerifiedArchiveSnapshot snapshot;
            using (var source = VerifiedArchiveSource.Open(directory.FullName))
            {
                Assert.Equal(CatalogVerification.NotTrustedSignature, await source.VerifyCatalogAsync([]));
                Assert.Equal(CatalogVerification.Success, await source.VerifyCatalogAsync([certificate.Thumbprint]));
                snapshot = source.Seal(snapshotPath);
            }

            using (snapshot)
            {
                var model = Assert.IsType<LocalItemInitModel>(LocalItemsInstallerHelper.ReadInitFile(snapshot));
                using var preview = new LocalPackPreview(model, directory.FullName, snapshot);
                File.WriteAllText(manifest, """{"StoreId":"ITEM01","Name":"Another version","Version":"2.0"}""");
                File.WriteAllText(settings, "other settings");
                File.WriteAllText(Path.Combine(directory.FullName, "later.txt"), "added after preview");

                var queue = new QueueManagerService();
                Assert.True(preview.TryEnqueue(queue, CancellationToken.None));
                Assert.False(preview.TryEnqueue(queue, CancellationToken.None));
                preview.Dispose();
                var selected = Assert.IsType<QueueItemModel>(queue.CurrentDownloadingItem);
                Assert.Equal(preview.OperationId, selected.OperationId);
                Assert.Same(snapshot, selected.VerifiedPack);
                string items = Path.Combine(scratch.FullName, "items");
                using var publication = new StoreItemFolders.LocalPackPublication(selected);
                var published = LocalPackItemReader.Prepare(selected, _ => null, items, publication);
                Assert.True(published.Success);
                publication.Commit();
                Assert.Equal("1.0", published.Result.Item1);
                Assert.Equal("Previewed settings", published.Result.Item3.name);
                string result = Path.Combine(items, "ITEM01");
                Assert.Equal("ordinary settings", File.ReadAllText(Path.Combine(result, "settings[1].txt")));
                Assert.False(File.Exists(Path.Combine(result, "later.txt")));
                Assert.Empty(File.ReadAllBytes(Path.Combine(result, "empty.txt")));
                Assert.Equal(File.ReadAllBytes(assembly), File.ReadAllBytes(Path.Combine(result, "nested", "fixture.dll")));
            }
            Assert.False(File.Exists(snapshotPath));
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    private static int IndexOf(byte[] haystack, byte[] needle)
    {
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            int j = 0;
            while (j < needle.Length && haystack[i + j] == needle[j])
                j++;
            if (j == needle.Length)
                return i;
        }
        return -1;
    }
}
