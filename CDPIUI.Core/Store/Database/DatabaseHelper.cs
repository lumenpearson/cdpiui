using System.Data;
using CDPIUI.Core.Basic;
using CDPIUI.Core.Data;
using CDPIUI.Shared;
using CDPIUI.Shared.Exceptions.Database;
using CDPIUI.Shared.Extensions;
using CDPIUI.Shared.Models;
using Microsoft.Data.Sqlite;

namespace CDPIUI.Core.Store.Database;

public class DatabaseHelper
{
    private readonly object _databaseRequestLock = new();

    private readonly string _localDatabaseConnectionString;

    private static DatabaseHelper? _instance;
    private static readonly object SyncRoot = new();

    public static DatabaseHelper Instance
    {
        get
        {
            lock (SyncRoot)
            {
                _instance ??= new DatabaseHelper();
                return _instance;
            }
        }
    }
    private DatabaseHelper() : this(CreateLocalConnectionString())
    {
    }

    internal DatabaseHelper(string connectionString)
    {
        _localDatabaseConnectionString = connectionString;
        InitializeDatabase();
    }

    private static string CreateLocalConnectionString()
    {
        string directory = Directories.StoreLocalCacheDirectory;
        Directory.CreateDirectory(directory);
        string databasePath = Path.Combine(directory, SharedConstants.DatabaseFileName);
        return new SqliteConnectionStringBuilder { DataSource = databasePath }.ConnectionString;
    }

    public void InitializeDatabase()
    {
        using var connection = new SqliteConnection(_localDatabaseConnectionString);
        connection.Open();

        var cmd = connection.CreateCommand();
        cmd.CommandText = @"
                CREATE TABLE IF NOT EXISTS Items (
                    Id TEXT PRIMARY KEY,
                    Type TEXT,
                    Directory TEXT,
                    Executable TEXT,
                    UpdateCheckUrl TEXT,
                    DownloadUrl TEXT,
                    DownloadFileType TEXT,
                    VersionControlType TEXT,
                    CurrentVersion TEXT,
                    RequiredItemIds TEXT,
                    DependentItemIds TEXT,
                    Icon TEXT,
                    Name TEXT,
                    ShortName TEXT,
                    Developer TEXT,
                    BackgroundColor TEXT
                );";
        lock (_databaseRequestLock)
        {
            try
            {
                cmd.ExecuteNonQuery();
                var prCmd = connection.CreateCommand();
                prCmd.CommandText = @"PRAGMA journal_mode=WAL";
                prCmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                Logger.Instance.CreateErrorLog(nameof(DatabaseHelper), $"{ex}");
            }
        }
    }

    public bool AddOrUpdateItem(DatabaseStoreItem item)
    {
        using var connection = new SqliteConnection(_localDatabaseConnectionString);
        connection.Open();

        var cmd = connection.CreateCommand();
        SetUpsertCommand(cmd, item);

        lock (_databaseRequestLock)
        {
            try
            {
                cmd.ExecuteNonQuery();
                return true;
            }
            catch (Exception ex)
            {
                Logger.Instance.CreateErrorLog(nameof(DatabaseHelper), $"{ex}");
                return false;
            }
        }
    }

    internal void AddRequiredItemReference(string dependencyId, string itemId, string version)
    {
        using var connection = new SqliteConnection(_localDatabaseConnectionString);
        connection.Open();

        lock (_databaseRequestLock)
        {
            try
            {
                using var transaction = connection.BeginTransaction(deferred: false);
                DatabaseStoreItem? dependency = ReadItemById(connection, dependencyId, transaction);
                if (dependency == null)
                    return;

                List<Tuple<string, string>> requirements = dependency.RequiredItemIds ?? [];
                if (requirements.Any(requirement => requirement.Item1 == itemId))
                    return;

                requirements.Add(Tuple.Create(itemId, version));
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "UPDATE Items SET RequiredItemIds = @Requirements WHERE Id = @Id";
                command.Parameters.AddWithValue("@Requirements", requirements.SerializeTuples()!);
                command.Parameters.AddWithValue("@Id", dependencyId);
                command.ExecuteNonQuery();
                transaction.Commit();
            }
            catch (SqliteException error)
            {
                Logger.Instance.CreateErrorLog(nameof(DatabaseHelper), error.ToString());
            }
        }
    }

    private static void SetUpsertCommand(SqliteCommand cmd, DatabaseStoreItem item)
    {
        cmd.CommandText = @"
                INSERT OR REPLACE INTO Items (Id, Type, Directory, Executable, UpdateCheckUrl, DownloadUrl, DownloadFileType, VersionControlType, 
                    CurrentVersion, RequiredItemIds, DependentItemIds, Icon, Name, ShortName, Developer, BackgroundColor)
                VALUES (@Id, @Type, @Directory, @Executable, @UpdateCheckUrl, @DownloadUrl, @DownloadFileType, @VersionControlType, @CurrentVersion,
                    @RequiredItemIds, @DependentItemIds, @Icon, @Name, @ShortName, @Developer, @BackgroundColor)";
        cmd.CommandType = CommandType.Text;

        // Microsoft.Data.Sqlite rejects a null parameter value: an item without developer,
        // icon or version was not saved although its installation was reported as done.
        cmd.Parameters.AddWithValue("@Id", item.Id);
        cmd.Parameters.AddWithValue("@Type", item.Type ?? string.Empty);
        cmd.Parameters.AddWithValue("@Directory", item.Directory ?? string.Empty);
        cmd.Parameters.AddWithValue("@Executable", item.Executable == null ? DBNull.Value : item.Executable);
        cmd.Parameters.AddWithValue("@UpdateCheckUrl", item.UpdateCheckUrl == null ? DBNull.Value : item.UpdateCheckUrl);
        cmd.Parameters.AddWithValue("@DownloadUrl", item.DownloadUrl == null ? DBNull.Value : item.DownloadUrl);
        cmd.Parameters.AddWithValue("@DownloadFileType", item.DownloadFileType == null ? DBNull.Value : item.DownloadFileType);
        cmd.Parameters.AddWithValue("@VersionControlType", item.VersionControlType ?? string.Empty);
        cmd.Parameters.AddWithValue("@CurrentVersion", item.CurrentVersion ?? string.Empty);
        cmd.Parameters.AddWithValue("@RequiredItemIds",
            (object)item.RequiredItemIds?.SerializeTuples() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@DependentItemIds",
            (object)item.DependentItemIds?.SerializeTuples() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@Icon", item.IconPath ?? string.Empty);
        cmd.Parameters.AddWithValue("@Name", item.Name ?? string.Empty);
        cmd.Parameters.AddWithValue("@ShortName", item.ShortName ?? string.Empty);
        cmd.Parameters.AddWithValue("@Developer", item.Developer ?? string.Empty);
        cmd.Parameters.AddWithValue("@BackgroundColor", item.BackgroundColor ?? string.Empty);
    }

    private void SaveRestoredDirectories(
        StoreItemPathResolver paths, IReadOnlyList<string> itemIds, List<DatabaseStoreItem> restoreFailures)
    {
        if (itemIds.Count == 0)
            return;

        using var connection = new SqliteConnection(_localDatabaseConnectionString);
        connection.Open();
        lock (_databaseRequestLock)
        {
            using var transaction = connection.BeginTransaction(deferred: false);
            foreach (string id in itemIds)
            {
                DatabaseStoreItem? current = ReadItemById(connection, id, transaction);
                if (current == null)
                    continue;

                string? restoredPath = paths.Resolve(id, current.Directory);
                if (restoredPath == null)
                    restoreFailures.Add(current);
                else
                    SaveRestoredDirectory(connection, transaction, id, current.Directory, restoredPath);
            }
            transaction.Commit();
        }
    }

    private static void SaveRestoredDirectory(
        SqliteConnection connection, SqliteTransaction transaction, string id, string? storedPath, string restoredPath)
    {
        if (string.Equals(storedPath, restoredPath, StringComparison.Ordinal))
            return;

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "UPDATE Items SET Directory = @NewPath WHERE Id = @Id AND Directory IS @StoredPath";
        cmd.Parameters.AddWithValue("@Id", id);
        cmd.Parameters.AddWithValue("@NewPath", restoredPath);
        cmd.Parameters.AddWithValue("@StoredPath", (object?)storedPath ?? DBNull.Value);

        if (cmd.ExecuteNonQuery() != 1)
            throw new IOException("The item directory could not be saved during database restoration.");
    }

    public DatabaseStoreItem? GetItemById(string id)
    {
        using var connection = new SqliteConnection(_localDatabaseConnectionString);
        connection.Open();

        lock (_databaseRequestLock)
            return ReadItemById(connection, id);
    }

    internal bool HasCompetingRemovalDirectoryRegistration(string itemId, string directory, StoreItemPathResolver paths)
    {
        using var connection = new SqliteConnection(_localDatabaseConnectionString);
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Directory FROM Items WHERE Id IS NOT @Id AND Directory IS NOT NULL";
        command.Parameters.AddWithValue("@Id", itemId);

        lock (_databaseRequestLock)
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetValue(0) is string otherDirectory && paths.ItemDirectoriesOverlap(directory, otherDirectory))
                    return true;
            }

            return false;
        }
    }

    private static DatabaseStoreItem? ReadItemById(
        SqliteConnection connection, string id, SqliteTransaction? transaction = null)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT * FROM Items WHERE Id = @Id";
        cmd.Parameters.AddWithValue("@Id", id);

        using var reader = cmd.ExecuteReader();
        return reader.Read() ? CreateItemFromReader(reader) : null;
    }

    public List<DatabaseStoreItem> GetItemsByType(string type)
    {
        var items = new List<DatabaseStoreItem>();

        using var connection = new SqliteConnection(_localDatabaseConnectionString);
        connection.Open();

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM Items WHERE Type = @Type";
        cmd.Parameters.AddWithValue("@Type", type);

        lock (_databaseRequestLock)
        {
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                DatabaseStoreItem item = CreateItemFromReader(reader);
                items.Add(item);
            }
        }

        return items;
    }

    public List<DatabaseStoreItem> GetAllInstalledItems()
    {
        var items = new List<DatabaseStoreItem>();

        using var connection = new SqliteConnection(_localDatabaseConnectionString);
        connection.Open();

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM Items";

        lock (_databaseRequestLock)
        {
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                DatabaseStoreItem item = CreateItemFromReader(reader);
                items.Add(item);
            }
        }

        return items;
    }

    /// <summary>Rechecks a stale item and updates its recovered path or removes its registration.</summary>
    public void UnregisterMissingItem(DatabaseStoreItem item)
    {
        if (item == null || string.IsNullOrEmpty(item.Id))
            return;

        var paths = new StoreItemPathResolver(Directories.DataDirectory, Directories.StoreItemsDirectory);
        using var connection = new SqliteConnection(_localDatabaseConnectionString);
        connection.Open();

        bool removed;
        lock (_databaseRequestLock)
        {
            // A different application instance can register this item after the initial read.
            using var transaction = connection.BeginTransaction(deferred: false);
            DatabaseStoreItem? current = ReadItemById(connection, item.Id, transaction);
            if (current == null)
                return;

            string? restoredPath = paths.Resolve(item.Id, current.Directory);
            removed = restoredPath == null;
            if (restoredPath == null)
            {
                using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = "DELETE FROM Items WHERE Id = @Id AND Directory IS @Directory";
                cmd.Parameters.AddWithValue("@Id", item.Id);
                cmd.Parameters.AddWithValue("@Directory", (object?)current.Directory ?? DBNull.Value);

                if (cmd.ExecuteNonQuery() != 1)
                    throw new IOException("The stale item registration could not be removed during database restoration.");
            }
            else
            {
                SaveRestoredDirectory(connection, transaction, item.Id, current.Directory, restoredPath);
            }
            transaction.Commit();
        }

        if (removed)
        {
            Logger.Instance.CreateWarningLog(nameof(DatabaseHelper),
                $"Cannot restore the directory of {item.Id}. Its registration was removed.");
        }
    }

    internal bool TryDeleteItemById(string id)
    {
        try
        {
            using var connection = new SqliteConnection(_localDatabaseConnectionString);
            connection.Open();

            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM Items WHERE Id = @Id";
            cmd.Parameters.AddWithValue("@Id", id);

            lock (_databaseRequestLock)
                cmd.ExecuteNonQuery();

            return true;
        }
        catch (SqliteException error)
        {
            Logger.Instance.CreateErrorLog(nameof(DatabaseHelper), error.ToString());
            return false;
        }
    }

    public bool IsItemInstalled(string id)
    {
        if (GetItemById(id) == null)
            return false;
        return true;
    }

    // A NULL in an optional column of one row made GetString throw and broke the list of all
    // installed items.
    private static string? GetStringOrNull(SqliteDataReader reader, string column)
    {
        int ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static DatabaseStoreItem CreateItemFromReader(SqliteDataReader reader)
    {
        return new DatabaseStoreItem
        {
            Id = reader.GetString(reader.GetOrdinal("Id")),
            Type = GetStringOrNull(reader, "Type"),
            Directory = GetStringOrNull(reader, "Directory"),
            Executable = GetStringOrNull(reader, "Executable"),
            UpdateCheckUrl = GetStringOrNull(reader, "UpdateCheckUrl"),
            DownloadUrl = GetStringOrNull(reader, "DownloadUrl"),
            DownloadFileType = GetStringOrNull(reader, "DownloadFileType"),
            VersionControlType = GetStringOrNull(reader, "VersionControlType"),
            CurrentVersion = GetStringOrNull(reader, "CurrentVersion"),
            RequiredItemIds = GetStringOrNull(reader, "RequiredItemIds")?.DeserializeTuples(),
            DependentItemIds = GetStringOrNull(reader, "DependentItemIds")?.DeserializeTuples(),
            IconPath = GetStringOrNull(reader, "Icon"),
            Name = GetStringOrNull(reader, "Name"),
            ShortName = GetStringOrNull(reader, "ShortName"),
            Developer = GetStringOrNull(reader, "Developer") ?? string.Empty,
            BackgroundColor = GetStringOrNull(reader, "BackgroundColor") ?? string.Empty,
        };
    }

    public UnprocessedOperationResultModel<EmptyResult> RegisterUserCustomItem(
        string applicationVersion,
        object defaultConfigItem,
        bool manual = false)
    {
        if (GetItemById(SharedConstants.LocalUserItemsId) != null && GetItemById(SharedConstants.ApplicationStoreId) != null && !manual)
        {
            return UnprocessedOperationResultModel<EmptyResult>.SuccessResult();
        }

        string localAppData = Directories.DataDirectory;
        string targetFolder = Directories.StoreLocalUserItemDirectory;

        try
        {
            Directory.CreateDirectory(targetFolder);
            Directory.CreateDirectory(Path.Combine(targetFolder, SharedConstants.LocalUserItemSiteListsFolder));
            Directory.CreateDirectory(Path.Combine(targetFolder, SharedConstants.LocalUserItemBinsFolder));
            Directory.CreateDirectory(Path.Combine(targetFolder, SharedConstants.LocalUserItemLocFolder));
        }
        catch (Exception ex)
        {
            return UnprocessedOperationResultModel<EmptyResult>.FailureResult(ex);
        }

        string jsonString = JSON.JSONConvertor.SerializeObject(defaultConfigItem);
        Logger.Instance.CreateDebugLog(nameof(DatabaseHelper), jsonString);
        File.WriteAllText(Path.Combine(targetFolder, "init.json"), jsonString);

        DatabaseStoreItem userItem = new()
        {
            Id = SharedConstants.LocalUserItemsId,
            Type = "configlist",
            Directory = targetFolder,
            Executable = null,
            UpdateCheckUrl = null,
            DownloadUrl = null,
            DownloadFileType = null,
            VersionControlType = "local",
            CurrentVersion = applicationVersion,
            RequiredItemIds = null,
            DependentItemIds = null,
            IconPath = "$STATICIMAGE(Store/empty.png)",
            Name = "Storage for custom items of current user",
            ShortName = "Local data storage",
            Developer = "Storik4",
            BackgroundColor = ""
        };

        if (!AddOrUpdateItem(userItem))
        {
            return UnprocessedOperationResultModel<EmptyResult>
                .FailureResult(new DatabaseUserItemRegistrationException());
        }

        DatabaseStoreItem applicationItem = new()
        {
            Id = SharedConstants.ApplicationStoreId,
            Type = "CDPIUIUpdateItem",
            Directory = Directories.DataDirectory,
            Executable = null,
            UpdateCheckUrl = null,
            DownloadUrl = null,
            DownloadFileType = null,
            VersionControlType = "local",
            CurrentVersion = applicationVersion,
            RequiredItemIds = null,
            DependentItemIds = null,
            IconPath = "$STATICIMAGE(Store/empty.png)",
            Name = "CDPI UI updates helper item",
            ShortName = "CDPI UI updates helper item",
            Developer = "Storik4",
            BackgroundColor = ""
        };

        if (!AddOrUpdateItem(applicationItem))
        {
            return UnprocessedOperationResultModel<EmptyResult>
                .FailureResult(new ApplicationItemRegistrationException());
        }

        return UnprocessedOperationResultModel<EmptyResult>.SuccessResult();
    }

    public OperationResultModel<List<DatabaseStoreItem>> RestorePaths()
    {
        var paths = new StoreItemPathResolver(Directories.DataDirectory, Directories.StoreItemsDirectory);

        List<string> itemsToUpdate = [];
        List<DatabaseStoreItem> restoreFailures = [];
        foreach (var item in GetAllInstalledItems())
        {
            string? restoredPath = paths.Resolve(item.Id, item.Directory);
            if (restoredPath == null)
                restoreFailures.Add(item);
            else if (item.Id != null && !string.Equals(restoredPath, item.Directory, StringComparison.Ordinal))
                itemsToUpdate.Add(item.Id);
        }

        SaveRestoredDirectories(paths, itemsToUpdate, restoreFailures);
        if (restoreFailures.Count > 0)
            return new()
            {
                Success = false,
                Result = restoreFailures,

                ErrorHappens = false
            };
        else
            return OperationResultModel<List<DatabaseStoreItem>>.SuccessResult();
    }
}
