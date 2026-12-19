using System.IO.Compression;
using CDPIUI.Shared.Basic.Filesystem;
using CDPIUI.Shared.Security;

namespace CDPIUI.Core.System;

/// <summary>
/// One immutable archive whose open handle binds later reads to the files held during catalog
/// verification. The backing file cannot be changed, renamed or deleted while this object lives.
/// </summary>
internal sealed class VerifiedArchiveSnapshot : IDisposable
{
    private readonly object _sync = new();
    private FileStream? _stream;

    internal VerifiedArchiveSnapshot(FileStream stream)
    {
        _stream = stream;
    }

    public string? ReadText(string relativePath)
    {
        lock (_sync)
        {
            FileStream stream = GetStream();
            stream.Position = 0;
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            string name = relativePath.Replace('\\', '/').TrimStart('/');
            ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(candidate =>
                !candidate.FullName.EndsWith('/') &&
                string.Equals(candidate.FullName, name, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
                return null;

            using StreamReader reader = new(entry.Open());
            return reader.ReadToEnd();
        }
    }

    public void ExtractTo(string destinationDirectory)
    {
        lock (_sync)
        {
            FileStream stream = GetStream();
            stream.Position = 0;
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            ArchivePaths.EnsureWithinLimits(archive.Entries);
            Directory.CreateDirectory(destinationDirectory);

            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string relativePath = entry.FullName.TrimEnd('/');
                if (relativePath.Length == 0)
                    continue;

                string destination = ArchivePaths.GetDestinationOrThrow(destinationDirectory, relativePath);
                ArchivePaths.EnsureNoReparsePoints(destinationDirectory, destination);
                if (entry.FullName.EndsWith('/'))
                {
                    Directory.CreateDirectory(destination);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                VerifiedArchiveFilePublication.Write(destinationDirectory, destination,
                    output => ArchivePaths.ExtractToStreamBounded(entry, output));
            }
        }
    }

    public VerifiedArchiveSource HoldMatchingTree(string directory)
    {
        lock (_sync)
        {
            FileStream stream = GetStream();
            stream.Position = 0;
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            ArchivePaths.EnsureWithinLimits(archive.Entries);
            VerifiedArchiveSource files = VerifiedArchiveSource.Open(directory);
            try
            {
                files.RequireMatch(archive);
                return files;
            }
            catch
            {
                files.Dispose();
                throw;
            }
        }
    }

    private FileStream GetStream() =>
        _stream ?? throw new ObjectDisposedException(nameof(VerifiedArchiveSnapshot));

    public void Dispose()
    {
        lock (_sync)
        {
            _stream?.Dispose();
            _stream = null;
        }
    }
}

/// <summary>
/// Holds every extracted member and its parent folders while the catalog verifier reads them.
/// </summary>
internal sealed class VerifiedArchiveSource : IDisposable
{
    private readonly string _root;
    private readonly ExecutableLease _parents = ExecutableLease.CreateEmpty();
    private readonly List<(string RelativePath, FileStream Stream)> _files = [];
    private readonly List<string> _directories = [];
    private readonly HashSet<string> _members = new(StringComparer.OrdinalIgnoreCase);

    private VerifiedArchiveSource(string root)
    {
        _root = root;
    }

    public static VerifiedArchiveSource Open(string directory)
    {
        string root = Path.GetFullPath(directory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var source = new VerifiedArchiveSource(root);
        try
        {
            source.OpenMembers();
            return source;
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    internal Task<CatalogVerification> VerifyCatalogAsync(IEnumerable<string> trustedThumbprints) =>
        CatalogVerifier.VerifyHeldFilesAsync(_root, _files, trustedThumbprints);

    internal void RequireMatch(ZipArchive archive)
    {
        var archiveDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/'))
                archiveDirectories.Add(entry.FullName.TrimEnd('/'));
            else
                entries.Add(entry.FullName, entry);
        }

        if (entries.Count != _files.Count || !archiveDirectories.SetEquals(_directories))
            throw new InvalidDataException("The publication folder does not match the verified archive members.");

        var expectedBytes = new byte[65536];
        var publishedBytes = new byte[expectedBytes.Length];
        foreach (var (relativePath, stream) in _files)
        {
            if (!entries.TryGetValue(relativePath, out var entry) || entry.Length != stream.Length)
                throw new InvalidDataException("The publication file does not match the verified archive member.");

            stream.Position = 0;
            using Stream expected = entry.Open();
            long remaining = entry.Length;
            while (remaining > 0)
            {
                int count = (int)Math.Min(expectedBytes.Length, remaining);
                expected.ReadExactly(expectedBytes.AsSpan(0, count));
                stream.ReadExactly(publishedBytes.AsSpan(0, count));
                if (!expectedBytes.AsSpan(0, count).SequenceEqual(publishedBytes.AsSpan(0, count)))
                    throw new InvalidDataException("The publication file does not match the verified archive member.");
                remaining -= count;
            }
        }

        EnsureMembershipUnchanged();
    }

    public VerifiedArchiveSnapshot Seal(string snapshotPath)
    {
        EnsureMembershipUnchanged();
        string fullSnapshotPath = Path.GetFullPath(snapshotPath);
        string rootPrefix = _root + Path.DirectorySeparatorChar;
        if (fullSnapshotPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The verified snapshot must be outside its source directory.");

        var output = new FileStream(
            fullSnapshotPath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.Read,
            81920,
            FileOptions.DeleteOnClose | FileOptions.SequentialScan);
        try
        {
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (string directory in _directories)
                    archive.CreateEntry(directory + "/", CompressionLevel.NoCompression);

                foreach (var file in _files)
                {
                    ZipArchiveEntry entry = archive.CreateEntry(file.RelativePath, CompressionLevel.NoCompression);
                    file.Stream.Position = 0;
                    using Stream target = entry.Open();
                    file.Stream.CopyTo(target);
                }
            }

            output.Flush(flushToDisk: true);
            output.Position = 0;
            return new VerifiedArchiveSnapshot(output);
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    private void OpenMembers()
    {
        List<Member> members = EnumerateMembers();
        long totalBytes = 0;
        foreach (Member member in members)
        {
            _members.Add(member.Key);
            if (member.IsDirectory)
            {
                _directories.Add(member.RelativePath);
                continue;
            }

            FileStream stream = OperatingSystem.IsWindows()
                ? _parents.OpenReadWithHeldParents(member.FullPath)
                : new FileStream(member.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                totalBytes = checked(totalBytes + stream.Length);
                if (totalBytes > ArchivePaths.MaxTotalBytes)
                    throw new InvalidDataException("The extracted archive contains more data than allowed.");
                _files.Add((member.RelativePath, stream));
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
    }

    private void EnsureMembershipUnchanged()
    {
        HashSet<string> current = EnumerateMembers()
            .Select(member => member.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!_members.SetEquals(current))
            throw new InvalidDataException("The signed archive changed while its catalog was being verified.");
    }

    private List<Member> EnumerateMembers()
    {
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
        };
        var members = new List<Member>();
        var directories = new Stack<string>();
        directories.Push(_root);
        while (directories.TryPop(out string? directory))
        {
            if (OperatingSystem.IsWindows())
                _parents.HoldDirectoryPath(directory);
            foreach (string path in Directory.EnumerateFileSystemEntries(directory, "*", options))
            {
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"The signed archive contains a link: {path}");
                if (members.Count >= ArchivePaths.MaxEntries)
                    throw new InvalidDataException("The signed archive exceeds its member limit.");

                bool isDirectory = (attributes & FileAttributes.Directory) != 0;
                if (isDirectory)
                    directories.Push(path);
                string relativePath = Path.GetRelativePath(_root, path).Replace('\\', '/');
                members.Add(new Member(path, relativePath, isDirectory));
            }
        }
        return members
            .OrderBy(member => member.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(member => member.RelativePath, StringComparer.Ordinal)
            .ToList();
    }

    public void Dispose()
    {
        foreach (var file in _files)
            file.Stream.Dispose();
        _files.Clear();
        _parents.Dispose();
    }

    private sealed record Member(string FullPath, string RelativePath, bool IsDirectory)
    {
        public string Key => (IsDirectory ? "D:" : "F:") + RelativePath;
    }
}
