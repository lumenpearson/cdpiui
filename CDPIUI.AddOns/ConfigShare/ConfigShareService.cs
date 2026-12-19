using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CDPIUI.Core.Basic;
using CDPIUI.Core.ComponentServices.Configuration;
using CDPIUI.Core.ComponentServices.Helpers.Configuration;
using CDPIUI.Core.Data;
using CDPIUI.Core.JSON;
using CDPIUI.Core.Store.Data;
using CDPIUI.Core.Store.Database;
using CDPIUI.Shared;
using CDPIUI.Shared.Basic.Filesystem;
using CDPIUI.Shared.Security;

namespace CDPIUI.AddOns.ConfigShare;

/// <summary>Portable, versioned single-preset ZIP format. No package install scripts are executed.</summary>
public sealed class ConfigShareService
{
    public const string Extension = ".cdpiconfig";
    internal const string SystemShareMarker = ".retain-for-system-share";
    internal const string ReferencePrefix = "share://";
    private const string ManifestName = "manifest.json";
    // A package holds site lists, IP sets, Lua scripts and fake packets. A large domain list with
    // some hundred thousand names has some MiB; the other files have some kilobytes. The reader
    // checks these limits before allocating an entry buffer for SHA-256 verification.
    internal const long MaxEntryBytes = 32L * 1024 * 1024;
    internal const long MaxTotalBytes = 64L * 1024 * 1024;
    private const long MaxCompressionRatio = 200;
    private const int MaxEntries = 4096;
    private const int MaxManifestBytes = 4 * 1024 * 1024;
    private const int ResourceBlockBytes = 81920;
    // More than the ZIP headers of MaxEntries entries with long names.
    private const long MaxHeaderBytes = 8L * 1024 * 1024;
    private static readonly SemaphoreSlim InstallGate = new(1, 1);

    public static bool IsSupported(string path) => Path.GetExtension(path).Equals(Extension, StringComparison.OrdinalIgnoreCase);
    public static bool IsWritablePackId(string? id) => id == SharedConstants.LocalUserItemsId || Guid.TryParse(id, out _);

    public static string? GetInstalledComponentId(ConfigItem config)
    {
        string? required = config.target?.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(required))
            return null;
        if (DatabaseHelper.Instance.GetItemById(required)?.Type == "component")
            return required;
        string zapret2 = HardcodedItemIds.ComponentIds[Components.Zapret2];
        return required == HardcodedItemIds.ComponentIds[Components.Zapret] &&
            DatabaseHelper.Instance.GetItemById(zapret2)?.Type == "component" ? zapret2 : null;
    }

    public static string? GetMissingComponentId(ConfigItem config) =>
        GetInstalledComponentId(config) == null ? config.target?.FirstOrDefault() : null;

    /// <summary>Called when opening the next export dialog, including after restarting the app.</summary>
    public static void CleanupPreviousSystemShares()
    {
        TryCleanup(() =>
        {
            if (!Directory.Exists(Directories.TempFilesDirectory))
                return;
            foreach (string directory in Directory.EnumerateDirectories(Directories.TempFilesDirectory, "*_ConfigShare_*"))
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0 &&
                    File.Exists(Path.Combine(directory, SystemShareMarker)))
                    DeleteTemporaryDirectory(directory);
        });
    }

    public IReadOnlyList<DatabaseStoreItem> GetDestinationPacks() => DatabaseHelper.Instance.GetItemsByType("configlist")
        .Where(item => IsWritablePackId(item.Id))
        .OrderBy(item => item.Id == SharedConstants.LocalUserItemsId ? 0 : 1)
        .ThenBy(item => item.ShortName ?? item.Name).ToList();

    public Task<ConfigSharePackage> ExportAsync(ConfigItem source, string name, string developer,
        string? componentDirectory = null) => ExportAsync(source, name, developer, componentDirectory, null);

    /// <summary>
    /// Asks for consent using the resolved external paths before reading their contents or creating a package.
    /// </summary>
    public async Task<ConfigSharePackage> ExportAsync(ConfigItem source, string name, string developer,
        string? componentDirectory, Func<IReadOnlyList<string>, Task<bool>>? confirmExternalResources)
    {
        try
        {
            ExportPlan plan = await Task.Run(() => PrepareExport(source, name, developer, componentDirectory));
            if (plan.ExternalPaths.Count > 0)
            {
                if (confirmExternalResources == null)
                {
                    throw new ConfigShareException("SHARE_EXTERNAL_RESOURCE_CONSENT_REQUIRED",
                        "External resource consent is required to export this preset.");
                }
                if (!await confirmExternalResources(plan.ExternalPaths))
                    throw new OperationCanceledException();
            }
            return await Task.Run(() => WriteExport(plan));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw Report("SHARE_EXPORT_FAILED", exception);
        }
    }

    private static ExportPlan PrepareExport(ConfigItem source, string name, string developer, string? componentDirectory)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(developer))
            throw new ConfigShareException("SHARE_NAME_REQUIRED", "Preset name and developer are required.");
        ConfigItem config = Clone(source);
        if (config.target is not { Count: > 0 } || string.IsNullOrWhiteSpace(config.startup_string))
            throw new ConfigShareException("SHARE_CONFIG_INVALID", "The preset has no component or startup arguments.");

        string packDirectory = Path.IsPathFullyQualified(source.packId ?? "") ? source.packId!
            : ConfigurationService.GetItemFolderFromPackId(source.packId ?? SharedConstants.LocalUserItemsId);
        componentDirectory ??= DatabaseHelper.Instance.GetItemById(config.target[0])?.Directory;
        var collector = new ConfigShareResources(config, packDirectory, componentDirectory);
        collector.Collect();

        ExportResource[] resources = collector.Files
            .Select(file => new ExportResource(file.Key, file.Value.ArchivePath, collector.IsEmptyResource(file.Key)))
            .ToArray();
        var externalPaths = Array.AsReadOnly(collector.Files
            .Where(file => file.Value.IsExternal)
            .Select(file => file.Key)
            .ToArray());

        name = name.Trim();
        config.name = config.not_converted_name = name;
        config.jparams ??= [];
        config.variables ??= [];
        config.packId = null;
        config.file_name = null;
        config.MarkAsRemoved = false;
        return new ExportPlan(config, name, developer.Trim(), resources, externalPaths);
    }

    private static ConfigSharePackage WriteExport(ExportPlan plan)
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            // Check the same options as import so the receiver can open the archive.
            ConfigShareResources.MapConfig(plan.Config, text =>
            {
                EnsureNoOutsideWrites(
                    text.Replace(ReferencePrefix, directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                    directory);
                return text;
            });
            var manifest = new ConfigShareManifest { Name = plan.Name, Developer = plan.Developer, Config = plan.Config };
            string archivePath = Path.Combine(directory, SafeFileName(plan.Name) + Extension);
            long total = 0;
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                foreach (ExportResource resource in plan.Resources)
                {
                    byte[] bytes = resource.IsEmpty ? [] : ReadBoundedFile(resource.SourcePath);
                    total += bytes.LongLength;
                    if (total > MaxTotalBytes || manifest.Resources.Count >= MaxEntries - 1)
                        throw new ConfigShareException("SHARE_TOO_LARGE", "The preset exceeds the package size or file count limit.");
                    using (var output = archive.CreateEntry(resource.ArchivePath, CompressionLevel.Optimal).Open())
                        output.Write(bytes);
                    manifest.Resources.Add(new ConfigShareResource
                    {
                        Path = resource.ArchivePath,
                        Length = bytes.Length,
                        Sha256 = Convert.ToHexString(SHA256.HashData(bytes))
                    });
                }
                byte[] manifestBytes = Encoding.UTF8.GetBytes(JSONConvertor.SerializeObject(manifest));
                if (manifestBytes.Length > MaxManifestBytes)
                    throw new ConfigShareException("SHARE_TOO_LARGE", "The preset metadata is too large.");
                using var outputManifest = archive.CreateEntry(ManifestName).Open();
                outputManifest.Write(manifestBytes);
            }
            Log($"Exported {manifest.Name}: {manifest.Resources.Count} resources.");
            return new ConfigSharePackage(directory, archivePath, manifest, plan.Config);
        }
        catch
        {
            DeleteTemporaryDirectory(directory);
            throw;
        }
    }

    private sealed record ExportPlan(ConfigItem Config, string Name, string Developer,
        IReadOnlyList<ExportResource> Resources, IReadOnlyList<string> ExternalPaths);

    private sealed record ExportResource(string SourcePath, string ArchivePath, bool IsEmpty);

    /// <summary>
    /// A shared preset may only write into its own files.
    /// </summary>
    internal static void EnsureNoOutsideWrites(string? text, string packageDirectory)
    {
        string? option = FileWritingOptions.FindOutsideWrite(text, [packageDirectory], baseDirectory: null);
        if (option != null)
            throw new ConfigShareException("SHARE_UNSAFE_OPTION",
                $"The preset writes a file outside of its package with {option}");
    }

    public Task<ConfigSharePackage> ReadAsync(string path) => ReadAsync(path, CancellationToken.None);

    public Task<ConfigSharePackage> ReadAsync(string path, CancellationToken cancellationToken) =>
        Task.Run(() => Read(path, cancellationToken), cancellationToken);

    public ConfigSharePackage Read(string path) => Read(path, CancellationToken.None);

    private ConfigSharePackage Read(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string directory = CreateTemporaryDirectory();
        try
        {
            // Opening the archive reads its central directory into memory, so the file size is
            // checked first: a valid package is not larger than its content and its headers.
            using var input = File.OpenRead(path);
            if (input.Length > MaxTotalBytes + MaxManifestBytes + MaxHeaderBytes)
                throw new ConfigShareException("SHARE_TOO_LARGE", "The package file is too large.");
            cancellationToken.ThrowIfCancellationRequested();
            using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
            var entries = IndexEntries(archive, directory, cancellationToken);
            var manifest = ReadManifest(entries, cancellationToken);
            var references = ExtractResources(manifest, entries, directory, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            ConfigItem config = Clone(manifest.Config);
            config.jparams ??= [];
            config.variables ??= [];
            AddParentReferences(references);
            ConfigShareResources.MapConfig(config, text =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ReplaceConfigReferences(text, references);
            });
            ConfigShareResources.MapConfig(config, text =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureNoOutsideWrites(text, directory);
                return text;
            });
            config.packId = directory;
            config.file_name = null;
            var writer = new ConfigShareResourceWriter(MaxEntryBytes, MaxTotalBytes, references);
            foreach (var resource in manifest.Resources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (resource.RewriteReferences)
                {
                    string destination = SafeDestination(directory, resource.Path);
                    writer.Rewrite(destination, destination, cancellationToken);
                }
                else
                    writer.AccountUnchanged(resource.Length);
            }
            cancellationToken.ThrowIfCancellationRequested();
            Log($"Opened {Path.GetFileName(path)}: {manifest.Resources.Count} resources.");
            return new ConfigSharePackage(directory, Path.GetFullPath(path), manifest, config);
        }
        catch (Exception exception)
        {
            DeleteTemporaryDirectory(directory);
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                throw;
            throw Report("SHARE_IMPORT_FAILED", exception);
        }
    }

    /// <summary>
    /// Checks the count, paths, sizes, links and compression ratio of every entry before
    /// anything is read, and indexes the entries by name.
    /// </summary>
    private static Dictionary<string, ZipArchiveEntry> IndexEntries(
        ZipArchive archive, string directory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (archive.Entries.Count == 0 || archive.Entries.Count > MaxEntries)
            throw new ConfigShareException("SHARE_ARCHIVE_INVALID", "Invalid archive file count.");
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SafeDestination(directory, entry.FullName);
            if (!entries.TryAdd(entry.FullName, entry))
                throw new ConfigShareException("SHARE_ARCHIVE_INVALID", "Duplicate entries.");
            // The declared sizes, before any entry is read. The manifest has its own limit.
            bool isManifest = entry.FullName.Equals(ManifestName, StringComparison.OrdinalIgnoreCase);
            if (entry.Length > (isManifest ? MaxManifestBytes : MaxEntryBytes) ||
                (!isManifest && (total += entry.Length) > MaxTotalBytes))
                throw new ConfigShareException("SHARE_TOO_LARGE", $"The entry {entry.FullName} exceeds the package size limit.");
            if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new ConfigShareException("SHARE_ARCHIVE_INVALID", "Symbolic links are not supported.");
            // Site lists compress well, but not a thousand times: a small file that unpacks to
            // the size limit only fills memory and disk.
            if (entry.Length > 1024 * 1024 && entry.Length > entry.CompressedLength * MaxCompressionRatio)
                throw new ConfigShareException("SHARE_ARCHIVE_INVALID", $"The entry {entry.FullName} is compressed too strongly.");
        }
        return entries;
    }

    private static ConfigShareManifest ReadManifest(
        Dictionary<string, ZipArchiveEntry> entries, CancellationToken cancellationToken)
    {
        if (!entries.TryGetValue(ManifestName, out var manifestEntry) || manifestEntry.Length > MaxManifestBytes)
            throw new ConfigShareException("SHARE_ARCHIVE_INVALID", "The archive has no valid manifest.");
        string json = Encoding.UTF8.GetString(ReadEntry(manifestEntry, MaxManifestBytes, cancellationToken));
        var manifest = JSONConvertor.DeserializeObject<ConfigShareManifest>(json)
            ?? throw new ConfigShareException("SHARE_ARCHIVE_INVALID", "The manifest is empty.");
        if (manifest.Version != 1)
            throw new ConfigShareException("SHARE_VERSION_UNSUPPORTED", $"Unsupported format version: {manifest.Version}.");
        if (string.IsNullOrWhiteSpace(manifest.Name) || string.IsNullOrWhiteSpace(manifest.Developer) ||
            manifest.Config?.target is not { Count: > 0 } || string.IsNullOrWhiteSpace(manifest.Config.target[0]) ||
            string.IsNullOrWhiteSpace(manifest.Config.startup_string) || manifest.Resources == null ||
            entries.Count != manifest.Resources.Count + 1)
            throw new ConfigShareException("SHARE_ARCHIVE_INVALID", "The preset metadata or resource list is invalid.");
        return manifest;
    }

    /// <summary>
    /// Writes each listed resource after its size and checksum match, and returns the map
    /// from its share:// reference to the extracted file.
    /// </summary>
    private static Dictionary<string, string> ExtractResources(
        ConfigShareManifest manifest, Dictionary<string, ZipArchiveEntry> entries, string directory,
        CancellationToken cancellationToken)
    {
        var references = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in manifest.Resources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (resource == null || !resource.Path.StartsWith("resources/", StringComparison.Ordinal) ||
                !entries.TryGetValue(resource.Path, out var entry) || resource.Length != entry.Length ||
                !references.TryAdd(ReferencePrefix + resource.Path, SafeDestination(directory, resource.Path).Replace('\\', '/')))
                throw new ConfigShareException("SHARE_ARCHIVE_INVALID", "Invalid or missing resource entry.");
            byte[] data = ReadEntry(entry, MaxEntryBytes, cancellationToken);
            if (!Convert.ToHexString(SHA256.HashData(data)).Equals(resource.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new ConfigShareException("SHARE_CHECKSUM_FAILED", $"Resource checksum mismatch: {resource.Path}");
            cancellationToken.ThrowIfCancellationRequested();
            string destination = SafeDestination(directory, resource.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.Read);
            for (int offset = 0; offset < data.Length; offset += ResourceBlockBytes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                output.Write(data.AsSpan(offset, Math.Min(ResourceBlockBytes, data.Length - offset)));
            }
        }
        return references;
    }

    public async Task<ConfigShareInstallResult> InstallAsync(ConfigSharePackage package, string displayName,
        string? packId = null, string? newPackName = null, ConfigItem? editedConfig = null)
    {
        await InstallGate.WaitAsync();
        try
        { return await Task.Run(() => Install(package, displayName, packId, newPackName, editedConfig)); }
        finally { InstallGate.Release(); }
    }

    private ConfigShareInstallResult Install(ConfigSharePackage package, string name, string? packId,
        string? newPackName, ConfigItem? editedConfig)
    {
        bool createPack = newPackName != null;
        packId = createPack ? Guid.NewGuid().ToString("D") : packId ?? SharedConstants.LocalUserItemsId;
        string? newPackDirectory = null;
        string? resourceDirectory = null;
        string? configPath = null;
        bool configCreated = false;
        try
        {
            string packDirectory = GetInstallPackDirectory(packId, name, newPackName);
            if (createPack)
            {
                if (Directory.Exists(packDirectory))
                    throw new IOException("Kit directory already exists.");
                Directory.CreateDirectory(packDirectory);
                newPackDirectory = packDirectory;
                File.WriteAllText(Path.Combine(packDirectory, "init.json"), JSONConvertor.SerializeObject(new ConfigInitItem
                { toggleListAvailable = [], localized_strings_directory = [] }));
            }
            string relativeRoot = "Shared/" + Guid.NewGuid().ToString("N");
            resourceDirectory = SafeDestination(packDirectory, relativeRoot);
            Directory.CreateDirectory(resourceDirectory);
            var (runtimeReferences, libraryReferences) = BuildInstallReferences(package, resourceDirectory, relativeRoot);
            CopyResources(package, resourceDirectory, libraryReferences);
            ConfigItem config = Clone(editedConfig ?? package.Config);
            ConfigShareResources.MapConfig(config, text => ReplaceConfigReferences(text, runtimeReferences));
            config.name = config.not_converted_name = name.Trim();
            config.packId = packId;
            string filename = SafeFileName(name) + "_" + Guid.NewGuid().ToString("N")[..8] + ".json";
            config.file_name = filename;
            configPath = SafeDestination(packDirectory, filename);
            using (var stream = new FileStream(configPath, FileMode.CreateNew))
            {
                configCreated = true;
                using var output = new StreamWriter(stream, new UTF8Encoding(false));
                output.Write(JSONConvertor.SerializeObject(config));
            }
            if (createPack && !DatabaseHelper.Instance.AddOrUpdateItem(CreatePackItem(packId, packDirectory, newPackName!, package, config)))
                throw new ConfigShareException("SHARE_DATABASE_FAILED", "Cannot register the new kit.");
            Log($"Installed shared preset in {packId}/{filename}.");
            return new ConfigShareInstallResult(filename, packId);
        }
        catch (Exception exception)
        {
            if (configCreated && configPath != null)
                TryCleanup(() => File.Delete(configPath));
            if (resourceDirectory != null)
                TryCleanup(() => Directory.Delete(resourceDirectory, true));
            if (newPackDirectory != null)
                TryCleanup(() => Directory.Delete(newPackDirectory, true));
            throw Report("SHARE_INSTALL_FAILED", exception);
        }
    }

    /// <summary>
    /// Checks the destination kit and the names, and returns the kit folder. A null
    /// <paramref name="newPackName"/> means an existing kit receives the preset.
    /// </summary>
    private static string GetInstallPackDirectory(string packId, string name, string? newPackName)
    {
        bool createPack = newPackName != null;
        if (!IsWritablePackId(packId))
            throw new ConfigShareException("SHARE_DESTINATION_INVALID", "Store kits cannot receive shared presets.");
        if (string.IsNullOrWhiteSpace(name) || (createPack && string.IsNullOrWhiteSpace(newPackName)))
            throw new ConfigShareException("SHARE_NAME_REQUIRED", "A preset and kit name are required.");
        string packDirectory = ConfigurationService.GetItemFolderFromPackId(packId);
        if (!createPack && DatabaseHelper.Instance.GetItemById(packId)?.Type != "configlist")
            throw new ConfigShareException("SHARE_DESTINATION_INVALID", "The selected kit is not installed.");
        return packDirectory;
    }

    /// <summary>
    /// Maps every form of a packaged resource path (temporary file, slash form, share://
    /// reference and their parents) to its runtime path for the preset and to its installed
    /// file for the copied resources.
    /// </summary>
    private static (Dictionary<string, string> Runtime, Dictionary<string, string> Library) BuildInstallReferences(
        ConfigSharePackage package, string resourceDirectory, string relativeRoot)
    {
        var runtimeReferences = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var libraryReferences = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in package.Manifest.Resources)
        {
            string source = SafeDestination(package.DirectoryPath, resource.Path);
            string target = SafeDestination(resourceDirectory, resource.Path);
            runtimeReferences[source] = "$GETCURRENTDIR()/" + relativeRoot + "/" + resource.Path;
            runtimeReferences[source.Replace('\\', '/')] = runtimeReferences[source];
            runtimeReferences[ReferencePrefix + resource.Path] = runtimeReferences[source];
            libraryReferences[source] = target.Replace('\\', '/');
            libraryReferences[source.Replace('\\', '/')] = libraryReferences[source];
            libraryReferences[ReferencePrefix + resource.Path] = libraryReferences[source];
        }
        AddParentReferences(runtimeReferences);
        AddParentReferences(libraryReferences);
        return (runtimeReferences, libraryReferences);
    }

    private static void CopyResources(ConfigSharePackage package, string resourceDirectory,
        IReadOnlyDictionary<string, string> libraryReferences)
    {
        var writer = new ConfigShareResourceWriter(MaxEntryBytes, MaxTotalBytes, libraryReferences);
        foreach (var resource in package.Manifest.Resources)
        {
            string source = SafeDestination(package.DirectoryPath, resource.Path);
            string destination = SafeDestination(resourceDirectory, resource.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (resource.RewriteReferences)
                writer.Rewrite(source, destination);
            else
                writer.CopyUnchanged(source, destination);
        }
    }

    private static DatabaseStoreItem CreatePackItem(string packId, string packDirectory, string newPackName,
        ConfigSharePackage package, ConfigItem config) => new()
    {
        Id = packId,
        Type = "configlist",
        Directory = packDirectory,
        Name = newPackName.Trim(),
        ShortName = newPackName.Trim(),
        Developer = package.Manifest.Developer,
        VersionControlType = "local",
        CurrentVersion = "1.0",
        IconPath = "$STATICIMAGE(Store/empty.png)",
        BackgroundColor = "",
        RequiredItemIds = [Tuple.Create(config.target![0], config.target.ElementAtOrDefault(1) ?? "0.0")],
        DependentItemIds = []
    };

    internal static ConfigItem Clone(ConfigItem config) => JSONConvertor.DeserializeObject<ConfigItem>(JSONConvertor.SerializeObject(config))!;

    private static void AddParentReferences(Dictionary<string, string> references)
    {
        foreach (var (source, destination) in references.ToArray())
        {
            string left = source.Replace('\\', '/');
            string right = destination.Replace('\\', '/');
            // All packaged files start with resources/<category>/... . Only expose their real parents.
            int boundary = left.IndexOf("resources/", StringComparison.Ordinal);
            if (boundary < 0)
                continue;
            while (left.LastIndexOf('/') > boundary + "resources".Length && right.LastIndexOf('/') >= 0)
            {
                left = left[..left.LastIndexOf('/')];
                right = right[..right.LastIndexOf('/')];
                references.TryAdd(left, right);
            }
        }
    }

    internal static string ReferencePattern(IReadOnlyDictionary<string, string> replacements) =>
        string.Join("|", replacements.Keys.OrderByDescending(key => key.Length).Select(Regex.Escape));

    internal static string ReplaceConfigReferences(string text, IReadOnlyDictionary<string, string> replacements)
    {
        if (replacements.Count == 0)
            return text;
        string pattern = ReferencePattern(replacements);
        int quoteScanOffset = 0;
        char quote = '\0';
        return Regex.Replace(text, pattern, match =>
        {
            string replacement = replacements[match.Value];
            // Matches advance left to right. Scan the previous match and gap in the original text.
            // Preserve existing quoting and quote otherwise bare path arguments.
            for (; quoteScanOffset < match.Index; quoteScanOffset++)
            {
                char current = text[quoteScanOffset];
                if (current is '"' or '\'')
                    quote = quote == current ? '\0' : quote == '\0' ? current : quote;
            }
            bool wholeValue = match.Index == 0 && match.Length == text.Length;
            return quote != '\0' || wholeValue ? replacement : '"' + replacement + '"';
        }, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
    }

    internal static string SafeDestination(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Contains('\\') || relative.Contains(':') ||
            relative.Split('/').Any(part => part is "" or "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                Regex.IsMatch(part, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)", RegexOptions.IgnoreCase)))
            throw new ConfigShareException("SHARE_ARCHIVE_INVALID", $"Unsafe resource path: {relative}");
        string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string destination = Path.GetFullPath(Path.Combine(fullRoot, relative));
        if (!destination.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new ConfigShareException("SHARE_ARCHIVE_INVALID", "Resource path leaves its destination.");
        // Imported archives never create links. Existing destination parents must not redirect writes either.
        for (string? parent = Path.GetDirectoryName(destination); parent != null && parent.Length >= fullRoot.Length - 1; parent = Path.GetDirectoryName(parent))
            if (Directory.Exists(parent) && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                throw new ConfigShareException("SHARE_DESTINATION_INVALID", "The destination contains a filesystem link.");
        return destination;
    }

    // The export uses the limit of the reader, so it never makes a package that the reader rejects.
    internal static byte[] ReadBoundedFile(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length > MaxEntryBytes)
            throw new ConfigShareException("SHARE_TOO_LARGE", path);
        using var output = new MemoryStream((int)input.Length);
        CopyBounded(input, output, MaxEntryBytes);
        return output.ToArray();
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry, long limit, CancellationToken cancellationToken)
    {
        // The checked declared size sets the buffer: an entry that holds more data cannot grow it.
        if (entry.Length > limit)
            throw new ConfigShareException("SHARE_TOO_LARGE", $"The entry {entry.FullName} exceeds the size limit.");
        cancellationToken.ThrowIfCancellationRequested();
        using var input = entry.Open();
        return ReadEntryContents(input, (int)entry.Length, cancellationToken);
    }

    internal static byte[] ReadEntryContents(Stream input, int length, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] data = new byte[length];
        int offset = 0;
        while (offset < length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = input.Read(data.AsSpan(offset, Math.Min(ResourceBlockBytes, length - offset)));
            if (count == 0)
                throw new InvalidDataException("Truncated ZIP entry.");
            offset += count;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (input.ReadByte() != -1)
            throw new ConfigShareException("SHARE_TOO_LARGE", "Resource exceeds declared size.");
        return data;
    }

    private static void CopyBounded(Stream input, Stream output, long limit)
    {
        byte[] buffer = new byte[ResourceBlockBytes];
        int count;
        long total = 0;
        while ((count = input.Read(buffer)) > 0)
        {
            if ((total += count) > limit)
                throw new ConfigShareException("SHARE_TOO_LARGE", "Resource exceeds declared size.");
            output.Write(buffer, 0, count);
        }
    }

    public static string SafeFileName(string name)
    {
        string safe = new(name.Trim().Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character).ToArray());
        safe = safe.TrimEnd('.', ' ');
        return "preset_" + (safe.Length > 80 ? safe[..80] : safe.Length == 0 ? "shared" : safe);
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Directories.TempFilesDirectory,
            FileSystemService.GetNewTempFileName("ConfigShare_" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(path);
        return path;
    }

    internal static void DeleteTemporaryDirectory(string path)
    {
        string root = Path.GetFullPath(Directories.TempFilesDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(path).Contains("_ConfigShare_", StringComparison.Ordinal) && Directory.Exists(path))
            TryCleanup(() => Directory.Delete(path, true));
    }

    private static void TryCleanup(Action cleanup)
    {
        try
        { cleanup(); }
        catch (Exception exception) { Logger.Instance.CreateWarningLog(nameof(ConfigShareService), $"Cleanup failed: {exception}"); }
    }

    private static void Log(string text)
    {
        try
        { Logger.Instance.CreateInfoLog(nameof(ConfigShareService), text); }
        catch { /* A logging failure must not roll back an already registered kit. */ }
    }
    internal static ConfigShareException Report(string code, Exception exception)
    {
        Logger.Instance.CreateWarningLog(nameof(ConfigShareService), $"{code}: {exception}");
        return exception as ConfigShareException ?? new ConfigShareException(code, exception.Message, exception);
    }
}
