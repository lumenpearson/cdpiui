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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublicationLeavesAnUnrelatedDirectoryAtTheFormerStagingName(bool replace)
    {
        string cache = replace ? CreateCache() : Path.Combine(_root, "cache");
        using var archive = CreateArchive();
        string? otherFolder = null;

        StoreRepositoryDownloader.ReplaceCacheFromArchive(archive, cache, (source, destination) =>
        {
            Directory.Move(source, destination);
            if (destination != cache)
                return;

            otherFolder = Directory.CreateDirectory(source).FullName;
            File.WriteAllText(Path.Combine(otherFolder, "other.txt"), "other owner");
        });

        Assert.Equal("new cache", File.ReadAllText(Path.Combine(cache, "init.json")));
        Assert.NotNull(otherFolder);
        Assert.True(Directory.Exists(otherFolder), "Cleanup removed a directory it no longer owned.");
        Assert.Equal("other owner", File.ReadAllText(Path.Combine(otherFolder, "other.txt")));
        Assert.Empty(Directory.GetDirectories(_root, "cache.previous-*"));
    }

    [Fact]
    public void RestoredCacheDoesNotLeaveAnUnusedStage()
    {
        string cache = CreateCache();
        using var archive = CreateArchive();
        var failure = new IOException("Publication failed.");

        var error = Assert.Throws<IOException>(() =>
            StoreRepositoryDownloader.ReplaceCacheFromArchive(archive, cache, (source, destination) =>
            {
                if (Path.GetFileName(source).StartsWith("cache.new-", StringComparison.Ordinal))
                    throw failure;
                Directory.Move(source, destination);
            }));

        Assert.Same(failure, error);
        Assert.Equal("previous cache", File.ReadAllText(Path.Combine(cache, "previous.txt")));
        Assert.Equal(cache, Assert.Single(Directory.GetDirectories(_root)));
    }

    [Fact]
    public void ConflictingTargetKeepsAllThreeDirectoriesForRecovery()
    {
        string cache = CreateCache();
        using var archive = CreateArchive();

        var error = Assert.Throws<RepositoryCacheRecoveryException>(() =>
            StoreRepositoryDownloader.ReplaceCacheFromArchive(archive, cache, (source, destination) =>
            {
                if (Path.GetFileName(source).StartsWith("cache.new-", StringComparison.Ordinal))
                {
                    Directory.CreateDirectory(cache);
                    File.WriteAllText(Path.Combine(cache, "other.txt"), "other owner");
                }
                Directory.Move(source, destination);
            }));

        Assert.Equal(cache, error.TargetCachePath);
        Assert.Equal("other owner", File.ReadAllText(Path.Combine(cache, "other.txt")));
        Assert.Equal("new cache", File.ReadAllText(Path.Combine(error.ExtractedCachePath, "init.json")));
        Assert.Equal("previous cache", File.ReadAllText(Path.Combine(error.PreviousCachePath, "previous.txt")));
    }

    private static MemoryStream CreateArchive()
    {
        var archive = new MemoryStream();
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("store-main/init.json").Open());
            writer.Write("new cache");
        }
        archive.Position = 0;
        return archive;
    }

    private string CreateCache()
    {
        string cache = Directory.CreateDirectory(Path.Combine(_root, "cache")).FullName;
        File.WriteAllText(Path.Combine(cache, "previous.txt"), "previous cache");
        return cache;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
