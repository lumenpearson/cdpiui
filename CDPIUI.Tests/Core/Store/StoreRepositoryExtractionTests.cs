using System.IO.Compression;
using CDPIUI.Core.Store.Repository;

namespace CDPIUI.Tests.Core.Store;

public sealed class StoreRepositoryExtractionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cdpiui-store-repo-").FullName;

    [Fact]
    public void RepositoryArchiveReplacesTheCacheWithTheBranchContents()
    {
        string cache = CreateCache();
        using var archive = new MemoryStream();
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("store-main/AddOns/Example/init.json");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("{\"name\":\"Example\"}");
        }
        archive.Position = 0;

        StoreRepositoryDownloader.ReplaceCacheFromArchive(archive, cache);

        Assert.Equal("{\"name\":\"Example\"}", File.ReadAllText(Path.Combine(cache, "AddOns", "Example", "init.json")));
        Assert.False(Directory.Exists(Path.Combine(cache, "store-main")));
        Assert.False(File.Exists(Path.Combine(cache, "previous.txt")));
        Assert.Equal(cache, Assert.Single(Directory.GetDirectories(_root)));
    }

    [Fact]
    public void UnreadableRepositoryArchivePreservesThePreviousCache()
    {
        string cache = CreateCache();
        using var archive = new MemoryStream("Incomplete archive"u8.ToArray());

        Assert.Throws<InvalidDataException>(() => StoreRepositoryDownloader.ReplaceCacheFromArchive(archive, cache));

        Assert.Equal("previous cache", File.ReadAllText(Path.Combine(cache, "previous.txt")));
        Assert.Equal(cache, Assert.Single(Directory.GetDirectories(_root)));
    }

    private string CreateCache()
    {
        string cache = Directory.CreateDirectory(Path.Combine(_root, "cache")).FullName;
        File.WriteAllText(Path.Combine(cache, "previous.txt"), "previous cache");
        return cache;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
