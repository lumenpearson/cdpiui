using System.Security.Cryptography;
using System.Text.Json;
using CDPIUI.Shared.Basic.Filesystem;

namespace CDPIUI.Tests.Shared;

public class UpdatePackageManifestTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "cdpiui-manifest-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        { Directory.Delete(_root, true); }
        catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public void SignedManifestPreservesAuthorizedDependencyOrder()
    {
        string first = WriteLayer("first", "1.1", "first catalog");
        string second = WriteLayer("second", "1.2", "second catalog");
        string main = WriteLayer(
            "main",
            "2.0",
            "main catalog",
            new("https://releases.example.test/1.1.cdpipatch", "1.1", CatalogDigest(first)),
            new("https://releases.example.test/1.2.cdpipatch", "1.2", CatalogDigest(second)));

        VerifyComposition([first, second, main], new Version("1.0"));

        UpdatePackageManifest manifest = Metadata(main).Manifest!;
        Assert.Equal(new[] { new Version("1.1"), new Version("1.2") },
            manifest.Dependencies.Select(dependency => dependency.Version));
    }

    [Fact]
    public void MainOnlyUpgradeRemainsAccepted()
    {
        string main = WriteLayer("main", "2.0", "main catalog");

        VerifyComposition([main], new Version("1.0"));
    }

    [Fact]
    public void ReorderedSignedLayersAreRejected()
    {
        string first = WriteLayer("first", "1.1", "first catalog");
        string second = WriteLayer("second", "1.2", "second catalog");
        string main = WriteLayer(
            "main",
            "2.0",
            "main catalog",
            new("https://releases.example.test/1.1.cdpipatch", "1.1", CatalogDigest(first)),
            new("https://releases.example.test/1.2.cdpipatch", "1.2", CatalogDigest(second)));

        Assert.Throws<InvalidDataException>(() =>
            VerifyComposition([second, first, main], new Version("1.0")));
    }

    [Fact]
    public void OmittedSignedLayerIsRejected()
    {
        string dependency = WriteLayer("dependency", "1.1", "dependency catalog");
        string main = WriteLayer(
            "main",
            "2.0",
            "main catalog",
            new Dependency("https://releases.example.test/1.1.cdpipatch", "1.1", CatalogDigest(dependency)));

        Assert.Throws<InvalidDataException>(() =>
            VerifyComposition([main], new Version("1.0")));
    }

    [Fact]
    public void RelabeledSignedLayerIsRejected()
    {
        string dependency = WriteLayer("dependency", "1.0", "dependency catalog");
        string main = WriteLayer(
            "main",
            "2.0",
            "main catalog",
            new Dependency("https://releases.example.test/1.1.cdpipatch", "1.1", CatalogDigest(dependency)));

        Assert.Throws<InvalidDataException>(() =>
            VerifyComposition([dependency, main], new Version("0.9")));
    }

    [Fact]
    public void ReplacedSignedCatalogIsRejected()
    {
        string dependency = WriteLayer("dependency", "1.1", "expected catalog");
        string main = WriteLayer(
            "main",
            "2.0",
            "main catalog",
            new Dependency("https://releases.example.test/1.1.cdpipatch", "1.1", CatalogDigest(dependency)));
        File.WriteAllText(Path.Combine(dependency, "catalog.cat"), "different signed catalog");

        Assert.Throws<InvalidDataException>(() =>
            VerifyComposition([dependency, main], new Version("1.0")));
    }

    [Fact]
    public void CurrentVersionSkipsOnlyAuthorizedPrefix()
    {
        string first = WriteLayer("first", "1.1", "first catalog");
        string second = WriteLayer("second", "1.2", "second catalog");
        string main = WriteLayer(
            "main",
            "2.0",
            "main catalog",
            new("https://releases.example.test/1.1.cdpipatch", "1.1", CatalogDigest(first)),
            new("https://releases.example.test/1.2.cdpipatch", "1.2", CatalogDigest(second)));

        VerifyComposition([second, main], new Version("1.1"));
    }

    [Fact]
    public void InstalledOrOlderMainVersionIsRejected()
    {
        string main = WriteLayer("main", "2.0", "main catalog");

        Assert.Throws<InvalidDataException>(() =>
            VerifyComposition([main], new Version("2.0")));
        Assert.Throws<InvalidDataException>(() =>
            VerifyComposition([main], new Version("2.1")));
    }

    [Fact]
    public void DuplicateManifestFieldIsRejected()
    {
        string layer = Path.Combine(_root, "duplicate");
        Directory.CreateDirectory(layer);
        File.WriteAllText(
            Path.Combine(layer, UpdatePackageManifest.FileName),
            """
            {"format_version":1,"product":"CDPIUI","version":"1.1","version":"9.9","dependencies":[]}
            """);

        Assert.Throws<InvalidDataException>(() => Metadata(layer));
    }

    private static void VerifyComposition(string[] layers, Version currentVersion) =>
        UpdatePackageManifest.VerifyComposition(layers.Select(Metadata).ToList(), currentVersion);

    private static UpdateLayerMetadata Metadata(string path) => new(
        UpdatePackageManifest.Parse(File.ReadAllText(Path.Combine(path, UpdatePackageManifest.FileName))),
        CatalogDigest(path));

    private string WriteLayer(
        string name,
        string version,
        string catalog,
        params Dependency[] dependencies)
    {
        string layer = Path.Combine(_root, name);
        Directory.CreateDirectory(layer);
        File.WriteAllText(Path.Combine(layer, "catalog.cat"), catalog);
        File.WriteAllText(
            Path.Combine(layer, UpdatePackageManifest.FileName),
            JsonSerializer.Serialize(new
            {
                format_version = UpdatePackageManifest.CurrentFormatVersion,
                product = UpdatePackageManifest.ProductName,
                version,
                dependencies,
            }));
        return layer;
    }

    private static string CatalogDigest(string layer)
    {
        byte[] catalog = File.ReadAllBytes(Path.Combine(layer, "catalog.cat"));
        return Convert.ToHexString(SHA256.HashData(catalog)).ToLowerInvariant();
    }

    private sealed record Dependency(string url, string version, string catalog_sha256);
}
