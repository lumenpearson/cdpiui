using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using CDPIUI.AddOns.ConfigShare;
using CDPIUI.Core.ComponentServices.Helpers.Configuration;
using CDPIUI.Core.JSON;

namespace CDPIUI.Tests.AddOns;

public sealed class ConfigShareReadTests : IDisposable
{
    private const string HostsPath = "resources/lists/hosts.txt";
    private const string HostsText = "example.com\n";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cdpiui-share-read-" + Guid.NewGuid().ToString("N"));

    public ConfigShareReadTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, true);

    [Fact]
    public void ValidPackageIsExtractedAndReferencesPointToItsFiles()
    {
        string archivePath = CreatePackage(CreateManifest());

        using ConfigSharePackage package = new ConfigShareService().Read(archivePath);

        string extracted = Path.Combine([package.DirectoryPath, .. HostsPath.Split('/')]);
        Assert.Equal(HostsText, File.ReadAllText(extracted));
        Assert.Equal(package.DirectoryPath, package.Config.packId);
        Assert.Null(package.Config.file_name);
        Assert.DoesNotContain("share://", package.Config.startup_string);
        Assert.Contains(extracted.Replace('\\', '/'), package.Config.startup_string);
        Assert.NotNull(package.Config.jparams);
        Assert.NotNull(package.Config.variables);
    }

    [Fact]
    public void PreviewRewritesAResourceThroughTheExtractedPathMap()
    {
        const string resourceText = "list = share://resources/lists/hosts.txt";
        var manifest = CreateManifest();
        var resource = manifest.Resources.Single();
        resource.RewriteReferences = true;
        resource.Length = Encoding.UTF8.GetByteCount(resourceText);
        resource.Sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resourceText)));
        string archivePath = CreatePackage(manifest, resourceText: resourceText);

        using ConfigSharePackage package = new ConfigShareService().Read(archivePath);

        string path = Path.Combine([package.DirectoryPath, .. HostsPath.Split('/')]);
        Assert.Equal("list = " + path.Replace('\\', '/'), File.ReadAllText(path));
    }

    [Fact]
    public void ConfigReferencesPreserveQuoteStateAcrossSeveralMatches()
    {
        const string destination = "D:/Preset Lists/hosts.txt";
        var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [HostsPath] = destination };
        const string source = """
            --first=resources/lists/hosts.txt --single='resources/lists/hosts.txt' --double="resources/lists/hosts.txt" --last=resources/lists/hosts.txt
            """;
        const string expected = """
            --first="D:/Preset Lists/hosts.txt" --single='D:/Preset Lists/hosts.txt' --double="D:/Preset Lists/hosts.txt" --last="D:/Preset Lists/hosts.txt"
            """;

        Assert.Equal(expected, ConfigShareService.ReplaceConfigReferences(source, replacements));
        Assert.Equal(destination, ConfigShareService.ReplaceConfigReferences(HostsPath, replacements));
    }

    [Fact]
    public void ConfigReferencesScanQuotesInThePreviousMatchedPath()
    {
        var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["resources/lists/team's.txt"] = "D:/Preset Lists/team's.txt",
            [HostsPath] = "D:/Preset Lists/hosts.txt",
        };
        const string source = """--first=resources/lists/team's.txt --other=resources/lists/hosts.txt""";
        const string expected = """--first="D:/Preset Lists/team's.txt" --other=D:/Preset Lists/hosts.txt""";

        Assert.Equal(expected, ConfigShareService.ReplaceConfigReferences(source, replacements));
    }

    [Fact]
    public void UnsupportedVersionIsRejected()
    {
        var manifest = CreateManifest();
        manifest.Version = 2;

        AssertRejected(CreatePackage(manifest), "SHARE_VERSION_UNSUPPORTED");
    }

    [Fact]
    public void ChecksumMismatchIsRejected()
    {
        var manifest = CreateManifest();
        manifest.Resources[0].Sha256 = new string('0', 64);

        AssertRejected(CreatePackage(manifest), "SHARE_CHECKSUM_FAILED");
    }

    [Fact]
    public void ResourceOutsideTheResourcesFolderIsRejected()
    {
        var manifest = CreateManifest();
        manifest.Resources[0].Path = "lists/hosts.txt";

        AssertRejected(CreatePackage(manifest, resourcePath: "lists/hosts.txt"), "SHARE_ARCHIVE_INVALID");
    }

    [Fact]
    public void UnlistedEntryIsRejected()
    {
        AssertRejected(CreatePackage(CreateManifest(), extraEntry: "resources/extra.txt"), "SHARE_ARCHIVE_INVALID");
    }

    [Fact]
    public void SymbolicLinkEntryIsRejected()
    {
        AssertRejected(CreatePackage(CreateManifest(), resourceAttributes: 0xA1FF << 16), "SHARE_ARCHIVE_INVALID");
    }

    [Fact]
    public void ArchiveWithoutManifestIsRejected()
    {
        AssertRejected(CreatePackage(manifest: null), "SHARE_ARCHIVE_INVALID");
    }

    [Fact]
    public void ManifestWithoutComponentIsRejected()
    {
        var manifest = CreateManifest();
        manifest.Config.target = [];

        AssertRejected(CreatePackage(manifest), "SHARE_ARCHIVE_INVALID");
    }

    [Fact]
    public void EntryOverTheSizeLimitIsRejectedBeforeItIsRead()
    {
        // Only the declared size is large: the reader must reject it without reading the entry.
        string archivePath = CreatePackage(CreateManifest());
        SetDeclaredLength(archivePath, HostsPath, ConfigShareService.MaxEntryBytes + 1, compressed: false);

        AssertRejected(archivePath, "SHARE_TOO_LARGE");
    }

    [Fact]
    public void PackageOverTheTotalLimitIsRejectedBeforeItIsRead()
    {
        string[] paths = ["resources/a.txt", "resources/b.txt", "resources/c.txt"];
        string archivePath = CreatePackage(CreateManifest(paths), paths);
        // Each entry is in the entry limit, and the ratio is 1, but together they are too large.
        long length = ConfigShareService.MaxTotalBytes / 3 + 1;
        foreach (string path in paths)
            SetDeclaredLength(archivePath, path, length, compressed: true);

        AssertRejected(archivePath, "SHARE_TOO_LARGE");
    }

    [Fact]
    public void RewrittenResourcePreservesUnicodeAndLongestReference()
    {
        string path = Path.Combine(_directory, "library.txt");
        File.WriteAllText(path, "☀️ SHARE://lists/hosts.txt share://lists 🚀", Encoding.Unicode);
        var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["share://lists"] = "D:/é/lists",
            ["share://lists/hosts.txt"] = "D:/ä/hosts.txt",
        };
        var writer = new ConfigShareResourceWriter(128, 256, replacements);

        writer.Rewrite(path, path);

        Assert.Equal(Encoding.UTF8.GetBytes("☀️ D:/ä/hosts.txt D:/é/lists 🚀"), File.ReadAllBytes(path));
    }

    [Fact]
    public void RewrittenAndUnchangedResourcesShareOneOutputBudget()
    {
        string source = Path.Combine(_directory, "library.txt");
        string first = Path.Combine(_directory, "first.txt");
        string second = Path.Combine(_directory, "second.txt");
        File.WriteAllText(source, "ref");
        var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ref"] = "é.txt",
        };
        var writer = new ConfigShareResourceWriter(10, 15, replacements);
        writer.AccountUnchanged(4);
        writer.Rewrite(source, first);

        var failure = Assert.Throws<ConfigShareException>(() => writer.Rewrite(source, second));

        Assert.Equal("SHARE_TOO_LARGE", failure.Code);
        Assert.Equal("é.txt", File.ReadAllText(first));
        Assert.Equal("ref", File.ReadAllText(source));
        Assert.True(!File.Exists(second) || new FileInfo(second).Length <= 5);
    }

    [Fact]
    public async Task CanceledPreviewDoesNotOpenItsSource()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        string missingArchive = Path.Combine(_directory, "not-created.cdpiconfig");

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new ConfigShareService().ReadAsync(missingArchive, cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.False(File.Exists(missingArchive));
    }

    [Fact]
    public void CancellationStopsEntryReadingBetweenOrdinaryChunks()
    {
        using var cancellation = new CancellationTokenSource();
        byte[] bytes = Encoding.UTF8.GetBytes("ordinary resource text");
        using var input = new CancelAfterFirstReadStream(bytes, cancellation);

        var exception = Assert.Throws<OperationCanceledException>(() =>
            ConfigShareService.ReadEntryContents(input, bytes.Length, cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.Equal(1, input.ReadCalls);
        Assert.Equal(3L, input.Position);
    }

    private sealed class CancelAfterFirstReadStream(byte[] bytes, CancellationTokenSource cancellation)
        : MemoryStream(bytes)
    {
        internal int ReadCalls { get; private set; }

        public override int Read(Span<byte> buffer)
        {
            int count = base.Read(buffer[..Math.Min(buffer.Length, 3)]);
            ReadCalls++;
            cancellation.Cancel();
            return count;
        }
    }

    private static void AssertRejected(string archivePath, string code)
    {
        var exception = Assert.Throws<ConfigShareException>(() => new ConfigShareService().Read(archivePath));
        Assert.Equal(code, exception.Code);
    }

    private static ConfigShareManifest CreateManifest(params string[] paths)
    {
        paths = paths.Length == 0 ? [HostsPath] : paths;
        return new()
        {
            Name = "Shared",
            Developer = "Tester",
            Config = new ConfigItem
            {
                target = ["component"],
                startup_string = string.Join(' ', paths.Select(path => "--hostlist=share://" + path)),
            },
            Resources = paths.Select(path => new ConfigShareResource
            {
                Path = path,
                Length = Encoding.UTF8.GetByteCount(HostsText),
                Sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(HostsText))),
            }).ToList(),
        };
    }

    private string CreatePackage(ConfigShareManifest manifest, string[] resourcePaths)
    {
        string archivePath = Path.Combine(_directory, "preset" + ConfigShareService.Extension);
        using var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create);
        WriteEntry(archive, "manifest.json", JSONConvertor.SerializeObject(manifest));
        foreach (string path in resourcePaths)
            WriteEntry(archive, path, HostsText);
        return archivePath;
    }

    /// <summary>
    /// Changes the sizes that the central directory declares for an entry; the data stays small.
    /// </summary>
    private static void SetDeclaredLength(string archivePath, string entryName, long length, bool compressed)
    {
        byte[] bytes = File.ReadAllBytes(archivePath);
        byte[] name = Encoding.UTF8.GetBytes(entryName);
        for (int offset = 0; offset + 46 <= bytes.Length; offset++)
        {
            if (BitConverter.ToUInt32(bytes, offset) != 0x02014b50 ||
                BitConverter.ToUInt16(bytes, offset + 28) != name.Length ||
                !bytes.AsSpan(offset + 46, name.Length).SequenceEqual(name))
                continue;
            BitConverter.GetBytes((uint)length).CopyTo(bytes, offset + 24);
            if (compressed)
                BitConverter.GetBytes((uint)length).CopyTo(bytes, offset + 20);
            File.WriteAllBytes(archivePath, bytes);
            return;
        }
        throw new InvalidOperationException($"No central directory entry {entryName}.");
    }

    private string CreatePackage(
        ConfigShareManifest? manifest,
        string resourcePath = HostsPath,
        string? extraEntry = null,
        int resourceAttributes = 0,
        string resourceText = HostsText)
    {
        string archivePath = Path.Combine(_directory, "preset" + ConfigShareService.Extension);
        using var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create);
        if (manifest != null)
            WriteEntry(archive, "manifest.json", JSONConvertor.SerializeObject(manifest));
        ZipArchiveEntry resource = WriteEntry(archive, resourcePath, resourceText);
        if (resourceAttributes != 0)
            resource.ExternalAttributes = resourceAttributes;
        if (extraEntry != null)
            WriteEntry(archive, extraEntry, "extra");
        return archivePath;
    }

    private static ZipArchiveEntry WriteEntry(ZipArchive archive, string name, string text)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name);
        using (var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false)))
            writer.Write(text);
        return entry;
    }
}
