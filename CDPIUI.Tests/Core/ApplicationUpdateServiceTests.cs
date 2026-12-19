using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CDPIUI.Core.Store.Application;
using CDPIUI.Shared.Basic.Filesystem;
using CDPIUI.Shared.Exceptions.Catalog;
using CDPIUI.Shared.Security;

namespace CDPIUI.Tests.Core;

public sealed class ApplicationUpdateServiceTests : IDisposable
{
    private const string First = "https://updates.example.test/first";
    private const string Second = "https://mirror.example.test/second";
    private readonly string _root = Directory.CreateTempSubdirectory("cdpiui-update-").FullName;
    private readonly List<string> _downloads = [];
    private string Output => Path.Combine(_root, "patch.cdpipatch");

    public ApplicationUpdateServiceTests() => File.WriteAllText(Output, "prior package");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task LegacySparsePatchSkipsOldAndFutureDependenciesAndSortsTheRest()
    {
        WriteLayer(_root, "main");
        WriteRequirements(_root, "3.0", Second, " ", First, First, Second);
        string[] versions = ["2.0", "1.0", "1.5", "3.0"];

        bool result = await Prepare((_, target) =>
        {
            string version = versions[_downloads.Count - 1];
            WriteRequirements(target, version);
            // Skipped legacy dependencies never needed a readable layer.
            if (version is "1.5" or "2.0")
                WriteLayer(target, version);
        });

        Assert.True(result);
        Assert.Equal(new[] { Second, First, First, Second }, _downloads);
        Assert.Equal(new[] { "1.5", "2.0", "main" }, Payloads());
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("""{"format_version":2,"product":"CDPIUI","version":"2.0","dependencies":[]}""")]
    [InlineData("""{"format_version":1,"product":"Other","version":"2.0","dependencies":[]}""")]
    public async Task InvalidPresentManifestNeverUsesLegacyRequirements(string manifest)
    {
        WriteLayer(_root, "main", manifest);
        WriteRequirements(_root, "3.0", First);

        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare());

        AssertUnchanged();
    }

    [Fact]
    public async Task CatalogFailurePrecedesControlParsingAndDownload()
    {
        WriteLayer(_root, "main", "{");
        WriteRequirements(_root, "3.0", First);
        using var rejected = new UpdatePackageReader((_, _) => Task.FromResult(CatalogVerification.FilesDoNotMatch));

        await Assert.ThrowsAsync<CatalogInvalid>(() => ApplicationUpdateService.PrepareAsync(
            _root, Output, new Version("1.0"), rejected, (_, _) => throw new InvalidOperationException()));

        AssertUnchanged();
    }

    [Fact]
    public async Task SignedPlanOverridesOuterRequirementsAndReusesHeldPayload()
    {
        string main = WriteLayer(_root, "main", Manifest("3.0",
            Dependency(First, "1.0", "old"), Dependency(Second, "2.0", "second")));
        WriteRequirements(_root, "1.0", First);

        bool result = await Prepare((url, target) =>
        {
            Assert.Equal(Second, url);
            WriteLayer(target, "second", Manifest("2.0"));
            WriteRequirements(target, "0.1");
            if (OperatingSystem.IsWindows())
            {
                foreach (string file in new[] { "catalog.cat", "update-manifest.json", "payload.txt" })
                    Assert.Throws<IOException>(() => File.WriteAllText(Path.Combine(main, file), "changed"));
            }
            // Later additions must never become part of the verified layer.
            File.WriteAllText(Path.Combine(main, "late.txt"), "not selected");
        });

        Assert.True(result);
        Assert.Equal(new[] { Second }, _downloads);
        Assert.Equal(new[] { "second", "main" }, Payloads());
        using var archive = ZipFile.OpenRead(Output);
        Assert.Null(archive.GetEntry("layers/1/late.txt"));
        Assert.NotNull(archive.GetEntry("layers/1/update-manifest.json"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyAndSignedLayersCannotBeCombined(bool signedMain)
    {
        WriteLayer(_root, "main", signedMain ? Manifest("3.0", Dependency(First, "2.0", "first")) : null);
        WriteRequirements(_root, "3.0", First);

        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare((_, target) =>
        {
            WriteLayer(target, "first", signedMain ? null : Manifest("2.0"));
            WriteRequirements(target, "2.0");
        }));

        Assert.Equal("prior package", File.ReadAllText(Output));
    }

    [Fact]
    public async Task LegacySkipCannotHideADependencyManifest()
    {
        WriteLayer(_root, "main");
        WriteRequirements(_root, "3.0", First);

        foreach (string version in new[] { "1.0", "4.0" })
        {
            foreach (string? descriptor in new[] { Manifest("2.0"), "{", null })
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => Prepare((_, target) =>
                {
                    string layer = WriteLayer(target, "unexpected", descriptor);
                    if (descriptor == null)
                        Directory.CreateDirectory(Path.Combine(layer, "UPDATE-MANIFEST.JSON"));
                    WriteRequirements(target, version);
                }));
                Assert.Equal("prior package", File.ReadAllText(Output));
            }
        }
    }

    [Fact]
    public async Task InvalidLaterUrlPreventsAllDownloads()
    {
        WriteLayer(_root, "main", Manifest("3.0", Dependency(First, "1.1", "first"),
            Dependency("http://updates.example.test/second", "2.0", "second")));

        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare());

        AssertUnchanged();
    }

    [Fact]
    public async Task HeldVerifierCanConsumeEveryMemberBeforeManifestParsingAndPublication()
    {
        string layer = WriteLayer(_root, "catalog content", Manifest("2.0"));
        string nested = Directory.CreateDirectory(Path.Combine(layer, "Assets")).FullName;
        File.WriteAllText(Path.Combine(nested, "item.txt"), "nested content");
        using var reader = new UpdatePackageReader((directory, files) =>
        {
            Assert.Equal(layer, directory);
            Assert.Contains(files, file => file.RelativePath == "Assets/item.txt");
            foreach (var (_, stream) in files)
                stream.CopyTo(Stream.Null);
            return Task.FromResult(CatalogVerification.Success);
        });

        UpdatePackageLayer verified = await reader.ReadAsync(layer);
        Assert.Equal(new Version("2.0"), verified.Metadata.Manifest?.Version);
        string expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("catalog content")));
        Assert.Equal(expected.ToLowerInvariant(), verified.Metadata.CatalogSha256);

        ApplicationUpdateService.Publish([verified], Output);
        using var archive = ZipFile.OpenRead(Output);
        using var nestedReader = new StreamReader(archive.GetEntry("layers/0/Assets/item.txt")!.Open());
        Assert.Equal("nested content", nestedReader.ReadToEnd());
    }

    [Fact]
    public async Task ChangedInventoryDuringCatalogComparisonIsRejected()
    {
        string layer = WriteLayer(_root, "main");
        using var reader = new UpdatePackageReader((_, _) =>
        {
            File.WriteAllText(Path.Combine(layer, "update-manifest.json"), Manifest("3.0"));
            return Task.FromResult(CatalogVerification.Success);
        });

        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadAsync(layer));
        AssertUnchanged();
    }

    [Fact]
    public async Task InterruptedArchiveWriteLeavesPriorPackageAndRemovesItsTemporaryFile()
    {
        using var reader = CreateReader();
        var layer = await reader.ReadAsync(WriteLayer(_root, "main"));
        reader.Dispose();

        Assert.Throws<ObjectDisposedException>(() => ApplicationUpdateService.Publish([layer], Output));

        AssertUnchanged();
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    private void AssertUnchanged()
    {
        Assert.Empty(_downloads);
        Assert.Equal("prior package", File.ReadAllText(Output));
    }

    // Only the catalog check is substituted. No endpoint, certificate or installed copy is used.
    private static UpdatePackageReader CreateReader() => new((directory, files) =>
    {
        Assert.True(File.Exists(Path.Combine(directory, "catalog.cat")));
        Assert.Contains(files, file => file.RelativePath == "catalog.cat");
        return Task.FromResult(CatalogVerification.Success);
    });

    private async Task<bool> Prepare(Action<string, string>? supply = null)
    {
        using var reader = CreateReader();
        return await ApplicationUpdateService.PrepareAsync(_root, Output, new Version("1.0"), reader, (url, target) =>
        {
            _downloads.Add(url);
            Directory.CreateDirectory(target);
            supply?.Invoke(url, target);
            return Task.FromResult(supply != null);
        });
    }

    private static void WriteRequirements(string directory, string version, params string[] urls) =>
        File.WriteAllText(Path.Combine(directory, "requirements.json"),
            JsonSerializer.Serialize(new { version, patch_urls = urls }));

    private static string Manifest(string version, params object[] dependencies) =>
        JsonSerializer.Serialize(new { format_version = 1, product = "CDPIUI", version, dependencies });

    private static object Dependency(string url, string version, string catalog) => new
    {
        url,
        version,
        catalog_sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(catalog))).ToLowerInvariant(),
    };

    private static string WriteLayer(string directory, string content, string? manifest = null)
    {
        string layer = Directory.CreateDirectory(Path.Combine(directory, "CDPIUI")).FullName;
        File.WriteAllText(Path.Combine(layer, "catalog.cat"), content);
        File.WriteAllText(Path.Combine(layer, "payload.txt"), content);
        if (manifest != null)
            File.WriteAllText(Path.Combine(layer, "update-manifest.json"), manifest);
        return layer;
    }

    private string[] Payloads()
    {
        using var archive = ZipFile.OpenRead(Output);
        return archive.Entries.Where(entry => entry.Name == "payload.txt").Select(entry =>
        {
            using var reader = new StreamReader(entry.Open());
            return reader.ReadToEnd();
        }).ToArray();
    }
}
