using CDPIUI.Core.Store.Database;
using Microsoft.Data.Sqlite;

namespace CDPIUI.Tests.Core.Store;

public sealed class StoreDependencyRegistrationTests : IDisposable
{
    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("cdpiui-dependency-row-");

    [Fact]
    public void AddingARequirementUpdatesOnlyExistingDependencyMetadata()
    {
        DatabaseHelper database = CreateDatabase();
        Assert.True(database.AddOrUpdateItem(new DatabaseStoreItem
        {
            Id = "ITEM01",
            Name = "Existing dependency",
            CurrentVersion = "1.2.3",
            Directory = Path.Combine(_scratch.FullName, "ITEM01"),
            RequiredItemIds = [Tuple.Create("OLDER", "2.0")]
        }));

        database.AddRequiredItemReference("ITEM01", "NEWITEM", "3.0");
        database.AddRequiredItemReference("ITEM01", "NEWITEM", "4.0");

        DatabaseStoreItem? item = database.GetItemById("ITEM01");
        Assert.NotNull(item);
        Assert.Equal("Existing dependency", item.Name);
        Assert.Equal("1.2.3", item.CurrentVersion);
        Assert.Equal(Path.Combine(_scratch.FullName, "ITEM01"), item.Directory);
        Assert.Collection(item.RequiredItemIds!,
            reference => Assert.Equal(Tuple.Create("OLDER", "2.0"), reference),
            reference => Assert.Equal(Tuple.Create("NEWITEM", "3.0"), reference));
    }

    [Fact]
    public void AddingARequirementDoesNotRestoreARemovedDependency()
    {
        DatabaseHelper database = CreateDatabase();
        Assert.True(database.AddOrUpdateItem(new DatabaseStoreItem { Id = "ITEM01" }));
        Assert.True(database.TryDeleteItemById("ITEM01"));

        database.AddRequiredItemReference("ITEM01", "NEWITEM", "3.0");

        Assert.Null(database.GetItemById("ITEM01"));
    }

    private DatabaseHelper CreateDatabase() =>
        new(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_scratch.FullName, "dependencies.sqlite"),
            Pooling = false
        }.ToString());

    public void Dispose() => _scratch.Delete(recursive: true);
}
