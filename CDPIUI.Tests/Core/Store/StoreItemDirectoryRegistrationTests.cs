using CDPIUI.Core.Store.Database;
using CDPIUI.Shared;
using Microsoft.Data.Sqlite;

namespace CDPIUI.Tests.Core.Store;

public sealed class StoreItemDirectoryRegistrationTests : IDisposable
{
    private const string SelectedId = "SELECTED01";
    private const string OtherId = "OTHER01";

    private readonly string _data = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cdpiui-registration-guard", "Data"));
    private readonly SqliteConnection _keeper;
    private readonly DatabaseHelper _database;

    private string Items => Path.Combine(_data, "Store", "Items");
    private StoreItemPathResolver Paths => new(_data, Items);

    public StoreItemDirectoryRegistrationTests()
    {
        string connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Guid.NewGuid().ToString("N"),
            Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        }.ToString();
        _keeper = new SqliteConnection(connectionString);
        _keeper.Open();
        _database = new DatabaseHelper(connectionString);
    }

    [Fact]
    public void UniqueLegacyDirectoryDoesNotConflictWithASiblingOrTheApplicationDataRoot()
    {
        string selected = Path.Combine(Items, "Legacy folder 1.0");
        AddRegistration(SelectedId, selected);
        AddRegistration(OtherId, Path.Combine(Items, "Legacy folder 1.0 notes"));
        AddRegistration(SharedConstants.ApplicationStoreId, _data);

        string stored = Assert.IsType<DatabaseStoreItem>(_database.GetItemById(SelectedId)).Directory!;
        string? resolved = Paths.Resolve(SelectedId, stored, path => path == selected);
        Assert.Equal(selected, resolved);
        Assert.False(_database.HasCompetingRemovalDirectoryRegistration(SelectedId, selected, Paths));
        Assert.Equal(selected, _database.GetItemById(SelectedId)?.Directory);
    }

    [Theory]
    [InlineData("Legacy folder 1.0", "legacy folder 1.0")]
    [InlineData("Legacy folder 1.0", "Legacy folder 1.0/Lists")]
    [InlineData("Legacy folder 1.0/Lists", "Legacy folder 1.0")]
    public void OverlappingRegistrationsConflict(string selectedName, string otherName)
    {
        string selected = Path.Combine(Items, selectedName);
        string other = Path.Combine(Items, otherName);
        AddRegistration(SelectedId, selected);
        AddRegistration(OtherId, other);

        Assert.True(_database.HasCompetingRemovalDirectoryRegistration(SelectedId, selected, Paths));
        Assert.Equal(selected, _database.GetItemById(SelectedId)?.Directory);
        Assert.Equal(other, _database.GetItemById(OtherId)?.Directory);
    }

    [Fact]
    public void ItemsRootRegistrationConflictsWithAChildButIsOutsideTheRemovalBoundary()
    {
        string selected = Path.Combine(Items, "Legacy folder 1.0");
        AddRegistration(SelectedId, selected);
        AddRegistration(OtherId, Items);

        Assert.True(_database.HasCompetingRemovalDirectoryRegistration(SelectedId, selected, Paths));
        Assert.False(_database.HasCompetingRemovalDirectoryRegistration(OtherId, Items, Paths));
        Assert.Equal(selected, _database.GetItemById(SelectedId)?.Directory);
        Assert.Equal(Items, _database.GetItemById(OtherId)?.Directory);
    }

    private void AddRegistration(string id, string directory) =>
        Assert.True(_database.AddOrUpdateItem(new DatabaseStoreItem { Id = id, Directory = directory }));

    public void Dispose() => _keeper.Dispose();
}
