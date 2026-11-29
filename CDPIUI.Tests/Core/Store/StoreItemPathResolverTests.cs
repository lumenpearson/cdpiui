using CDPIUI.Core.Store.Database;
using CDPIUI.Shared;

namespace CDPIUI.Tests.Core.Store;

public sealed class StoreItemPathResolverTests
{
    private readonly string _data = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cdpiui-restore", "Data"));
    private string Items => Path.Combine(_data, "Store", "Items");
    private StoreItemPathResolver Resolver => new(_data, Items);

    [Fact]
    public void ExistingDataDescendantIsComparedAfterNormalization()
    {
        string expected = Path.Combine(_data, "Imported", "MAIN01");
        string stored = Path.Combine(_data, "Imported", ".", "MAIN01")
            .Replace(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        Assert.Equal(expected, Resolver.Resolve("MAIN01", stored, path => path == expected));
    }

    [Fact]
    public void ComparisonPreservesExistingDataWithDifferentPathCase()
    {
        string stored = Path.Combine(_data, "Imported", "MAIN01").ToLowerInvariant();
        string normalized = Path.GetFullPath(stored);

        Assert.Equal(normalized, Resolver.Resolve("MAIN01", stored,
            path => string.Equals(path, normalized, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void OnlyTheApplicationRecordResolvesToTheDataRoot()
    {
        bool Exists(string directory) => directory == _data;

        Assert.Equal(_data, Resolver.Resolve(SharedConstants.ApplicationStoreId, _data, Exists));
        Assert.Null(Resolver.Resolve("ORDINARY01", _data, Exists));
    }

    [Fact]
    public void AnOrdinaryMovedItemUsesItsExistingFolderUnderTheCurrentItemsRoot()
    {
        string previous = Path.Combine(_data + "-before-move", "Legacy folder 1.0");
        string expected = Path.Combine(Items, "Legacy folder 1.0");
        var inspected = new List<string>();

        string? actual = Resolver.Resolve("ITEM01", previous, path =>
        {
            inspected.Add(path);
            return path == expected;
        });

        Assert.Equal(expected, actual);
        Assert.Equal(expected, Assert.Single(inspected));
    }

    [Fact]
    public void ADirectoryThatOnlyExistsAtThePreviousLocationKeepsNoRestoredPath()
    {
        string previous = Path.Combine(_data + "-before-move", "LEGACY01");
        var inspected = new List<string>();

        string? actual = Resolver.Resolve("LEGACY01", previous, path =>
        {
            inspected.Add(path);
            return path == previous;
        });

        Assert.Null(actual);
        Assert.Equal(Path.Combine(Items, "LEGACY01"), Assert.Single(inspected));
    }

    [Fact]
    public void LocalUserStorageUsesItsFixedFolder()
    {
        string oldLocation = Path.Combine(_data, "Local data");
        string expected = Path.Combine(Items, SharedConstants.LocalUserItemsId);

        Assert.Equal(expected, Resolver.Resolve(SharedConstants.LocalUserItemsId, oldLocation, _ => true));
        Assert.Null(Resolver.Resolve(SharedConstants.LocalUserItemsId, oldLocation, path => path == oldLocation));
    }

    [Fact]
    public void MissingDirectoryUsesTheExistingItemIdFolder()
    {
        string expected = Path.Combine(Items, "ITEM01");

        Assert.Equal(expected, Resolver.Resolve("ITEM01", null, path => path == expected));
        Assert.Null(Resolver.Resolve("ITEM01", null, _ => false));
    }
}
