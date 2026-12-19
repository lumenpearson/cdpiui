using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using CDPIUI.Shared.Basic.Filesystem;
using CDPIUI.Shared.Exceptions.Catalog;
using CDPIUI.Shared.Security;

namespace CDPIUI.Tests.Shared;

public class UpdatePackageCatalogTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HeldUpdateLayerAcceptsTheSignedWindowsCatalog(bool useManifest)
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
            if (useManifest)
            {
                File.WriteAllText(Path.Combine(directory.FullName, UpdatePackageManifest.FileName),
                    """{"format_version":1,"product":"CDPIUI","version":"2.0","dependencies":[]}""");
            }
            string settings = Path.Combine(directory.FullName, "settings[1].txt");
            string empty = Path.Combine(directory.FullName, "empty.txt");
            string nested = directory.CreateSubdirectory("nested").FullName;
            string assembly = Path.Combine(nested, "fixture.dll");
            File.WriteAllText(settings, "ordinary settings");
            File.WriteAllBytes(empty, []);
            File.Copy(typeof(UpdatePackageCatalogTests).Assembly.Location, assembly);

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

            string digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(catalog))).ToLowerInvariant();
            using (var reader = new UpdatePackageReader([certificate.Thumbprint]))
            {
                UpdatePackageLayer layer = await reader.ReadAsync(directory.FullName);
                Assert.Equal(useManifest ? new Version("2.0") : null, layer.Metadata.Manifest?.Version);
                Assert.Equal(digest, layer.Metadata.CatalogSha256);
            }

            File.AppendAllText(settings, "changed");
            using var rejected = new UpdatePackageReader([certificate.Thumbprint]);
            await Assert.ThrowsAsync<CatalogInvalid>(() => rejected.ReadAsync(directory.FullName));
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }
}
