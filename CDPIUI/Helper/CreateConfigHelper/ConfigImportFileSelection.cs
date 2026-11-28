#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using CDPIUI.Shared.Basic.Filesystem;

namespace CDPIUI.Helper.CreateConfigHelper;

internal sealed record ConfigImportFileChoice(string OriginalPath, string SourcePath, bool IsAutomatic);

internal sealed class ConfigImportIncompleteException(IEnumerable<string> paths, Exception failure)
    : IOException("The incomplete import retained these files." + Environment.NewLine +
        string.Join(Environment.NewLine, paths), failure)
{
}

// Records selections without writing. The caller commits them after the outer dialog accepts.
internal sealed class ConfigImportFileSelection(string root, string listFolder, string binFolder, string batch)
{
    private readonly string _root = Path.GetFullPath(root);
    private readonly Dictionary<string, ConfigImportFileChoice> _choices = new(StringComparer.OrdinalIgnoreCase);

    public string GetDestinationFolder(string originalPath)
    {
        string category = Path.GetExtension(originalPath).Equals(".txt", StringComparison.OrdinalIgnoreCase)
            ? listFolder
            : binFolder;
        return GetDirectChildPath(GetDirectChildPath(_root, category), batch);
    }

    public void Stage(ConfigImportFileChoice choice) => _choices.Add(choice.OriginalPath, choice);

    public Dictionary<string, string> Commit()
    {
        Dictionary<string, string> references = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> destinations = new(StringComparer.OrdinalIgnoreCase);
        List<(string Source, string Destination)> copies = [];

        // Check the entire batch before making the first directory or copying a file.
        foreach (ConfigImportFileChoice choice in _choices.Values)
        {
            string directory = GetDestinationFolder(choice.OriginalPath);
            string leaf = choice.IsAutomatic
                ? Path.GetFileName(Regex.Replace(choice.OriginalPath, @"%[A-Za-z0-9_]+%", ""))
                : Path.GetFileName(choice.SourcePath);
            string destination = GetDirectChildPath(directory, leaf);
            EnsureSafeDestination(destination);
            if (Path.Exists(directory) || !destinations.Add(destination))
            {
                throw new IOException($"The import destination is already in use: {destination}");
            }

            bool generatedHostList = choice.IsAutomatic && string.Equals(
                Path.GetFileNameWithoutExtension(choice.SourcePath), "autohostlist", StringComparison.OrdinalIgnoreCase);
            if (!generatedHostList)
            {
                if (!File.Exists(choice.SourcePath))
                {
                    throw new FileNotFoundException("The selected file is unavailable.", choice.SourcePath);
                }
                copies.Add((choice.SourcePath, destination));
            }

            references.Add(choice.OriginalPath,
                "$GETCURRENTDIR()/" + Path.GetRelativePath(_root, destination).Replace('\\', '/'));
        }

        CopyFiles(copies);
        return references;
    }

    private void CopyFiles(List<(string Source, string Destination)> copies)
    {
        List<FileStream> inputs = new(copies.Count);
        List<string> outputs = new(copies.Count);
        try
        {
            // Complete the input opens before creating any destination.
            foreach (var (source, _) in copies)
            {
                inputs.Add(new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read));
            }

            for (int i = 0; i < copies.Count; i++)
            {
                string destination = copies[i].Destination;
                EnsureSafeDestination(destination);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                EnsureSafeDestination(destination);

                using FileStream output = new(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                outputs.Add(destination);
                inputs[i].CopyTo(output);
                output.Flush();
            }
        }
        catch (Exception failure) when (outputs.Count > 0)
        {
            throw new ConfigImportIncompleteException(outputs, failure);
        }
        finally
        {
            foreach (FileStream input in inputs)
            {
                input.Dispose();
            }
        }
    }

    private void EnsureSafeDestination(string path)
    {
        if (!TrustedPathValidator.IsInside(path, [_root]))
        {
            throw new IOException($"The import destination is outside its allowed folder or follows a link: {path}");
        }
    }

    private static string GetDirectChildPath(string parent, string leaf)
    {
        if (string.IsNullOrWhiteSpace(leaf) || leaf != Path.GetFileName(leaf) ||
            leaf.EndsWith('.') || leaf.EndsWith(' ') ||
            leaf.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            leaf.Contains('/') || leaf.Contains('\\') ||
            Regex.IsMatch(leaf, @"^(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            throw new IOException($"Invalid import destination name: {leaf}");
        }

        string child = Path.GetFullPath(Path.Combine(parent, leaf));
        if (!string.Equals(Path.GetDirectoryName(child), Path.TrimEndingDirectorySeparator(parent),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("The import destination must be a direct child of its folder.");
        }

        return child;
    }
}
