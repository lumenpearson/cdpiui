using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using CDPIUI.Shared.Exceptions.Catalog;
using CDPIUI.Shared.Security;

namespace CDPIUI.Shared.Basic.Filesystem;

/// <summary>
/// Holds the selected files from before the catalog comparison until the caller finishes
/// composing the update. The extracted files and their parents cannot move on Windows.
/// </summary>
public sealed class UpdatePackageReader : IDisposable
{
    internal delegate Task<CatalogVerification> VerifyLayer(
        string directory, IReadOnlyCollection<(string RelativePath, FileStream Stream)> files);

    private readonly ExecutableLease _parents = ExecutableLease.CreateEmpty();
    private readonly List<FileStream> _files = new();
    private readonly VerifyLayer _verify;
    private long _totalBytes;

    public UpdatePackageReader(IEnumerable<string> trustedCertificates)
        : this((directory, files) => CatalogVerifier.VerifyHeldFilesAsync(directory, files, trustedCertificates)) { }

    internal UpdatePackageReader(VerifyLayer verify) => _verify = verify;

    public async Task<UpdatePackageLayer> ReadAsync(string directory)
    {
        string root = Path.GetFullPath(directory);
        bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        if (windows)
            _parents.HoldDirectoryPath(root);

        var members = new Dictionary<string, FileStream>(StringComparer.OrdinalIgnoreCase);
        foreach (string relative in EnumerateMembers(root))
        {
            if (_files.Count >= ArchivePaths.MaxEntries)
                throw new InvalidDataException("Too many files in the composed update.");
            string path = Path.Combine(root, relative);
            FileStream file = windows ? _parents.OpenReadWithHeldParents(path) : File.OpenRead(path);
            _files.Add(file);
            if (!members.TryAdd(relative, file) || file.Length > ArchivePaths.MaxTotalBytes - _totalBytes)
                throw new InvalidDataException("A duplicate or oversized update member was found.");
            _totalBytes += file.Length;
        }

        // Catalog member names use slash separators. Verify the same handles used for assembly.
        var files = members.Select(member => (member.Key.Replace('\\', '/'), member.Value)).ToArray();
        if (!members.TryGetValue("catalog.cat", out FileStream? catalog) ||
            await _verify(root, files).ConfigureAwait(false) != CatalogVerification.Success)
            throw new CatalogInvalid();

        // Do not admit a name that appeared during the catalog comparison.
        if (!members.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(EnumerateMembers(root)))
            throw new InvalidDataException("The update layer changed during verification.");

        UpdatePackageManifest? manifest = null;
        if (members.TryGetValue(UpdatePackageManifest.FileName, out FileStream? descriptor))
        {
            if (descriptor.Length > 1024 * 1024)
                throw new InvalidDataException("The update manifest exceeds 1 MiB.");
            descriptor.Position = 0;
            using var reader = new StreamReader(descriptor, new UTF8Encoding(false, true),
                detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            manifest = UpdatePackageManifest.Parse(reader.ReadToEnd());
        }

        using var sha = SHA256.Create();
        catalog.Position = 0;
        string digest = BitConverter.ToString(sha.ComputeHash(catalog)).Replace("-", "").ToLowerInvariant();
        return new UpdatePackageLayer(new UpdateLayerMetadata(manifest, digest), members);
    }

    private static IEnumerable<string> EnumerateMembers(string root)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
        };
        foreach (string path in Directory.EnumerateFileSystemEntries(root, "*", options))
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("An update layer contains a link.");
            string relative = Path.GetRelativePath(root, path);
            if ((attributes & FileAttributes.Directory) == 0)
                yield return relative;
            else if (relative.Equals(UpdatePackageManifest.FileName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The update manifest must be a regular file.");
        }
    }

    public void Dispose()
    {
        foreach (FileStream file in _files)
            file.Dispose();
        _parents.Dispose();
    }
}

/// <summary>Valid for the lifetime of the reader that verified the layer.</summary>
public sealed class UpdatePackageLayer
{
    private readonly IReadOnlyDictionary<string, FileStream> _members;

    internal UpdatePackageLayer(UpdateLayerMetadata metadata, IReadOnlyDictionary<string, FileStream> members)
    {
        Metadata = metadata;
        _members = members;
    }

    public UpdateLayerMetadata Metadata { get; }

    public void CopyTo(ZipArchive archive, int index)
    {
        foreach (var member in _members)
        {
            string relative = member.Key.Replace('\\', '/');
            using Stream output = archive.CreateEntry($"layers/{index}/{relative}").Open();
            member.Value.Position = 0;
            member.Value.CopyTo(output);
        }
    }
}
