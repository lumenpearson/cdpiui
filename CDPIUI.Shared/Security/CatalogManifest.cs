using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CDPIUI.Shared.Basic.Filesystem;

namespace CDPIUI.Shared.Security;

/// <summary>Compares a catalog member list with files already held by the archive reader.</summary>
internal sealed class CatalogManifest
{
    public const int MaximumOutputCharacters = 16 * 1024 * 1024;
    private readonly Dictionary<string, string> _digests = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _algorithm;

    private CatalogManifest(string algorithm) => _algorithm = algorithm;

    public static CatalogManifest? Parse(string output)
    {
        using var content = new StringReader(output);
        if (content.ReadLine() != "CDPIUI-CATALOG-V1")
            return null;
        string? algorithm = content.ReadLine();
        if (algorithm is not ("SHA256" or "SHA1"))
            return null;

        var manifest = new CatalogManifest(algorithm);
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        int digestLength = algorithm == "SHA256" ? 64 : 40;
        try
        {
            string? line;
            while ((line = content.ReadLine()) != null)
            {
                int separator = line.IndexOf(':');
                if (separator <= 0 || manifest._digests.Count >= ArchivePaths.MaxEntries)
                    return null;

                string path = utf8.GetString(Convert.FromBase64String(line.Substring(0, separator))).Replace('\\', '/');
                if (path.Split('/').Any(part => part.Length == 0 || part is "." or ".." || part.Contains(':')))
                    return null;

                string digest = line.Substring(separator + 1);
                if (digest.Length != 0 && (digest.Length != digestLength || digest.Any(c => !Uri.IsHexDigit(c))))
                    return null;
                if (!manifest._digests.TryAdd(path, digest))
                    return null;
            }
            return manifest;
        }
        catch (Exception exception) when (exception is FormatException or DecoderFallbackException)
        {
            return null;
        }
    }

    public bool Matches(IReadOnlyCollection<(string RelativePath, FileStream Stream)> files, string catalogName)
    {
        using var hash = new WindowsCatalogHash(_algorithm);
        var compared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (relativePath, stream) in files)
        {
            if (string.Equals(relativePath, catalogName, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!compared.Add(relativePath) || !_digests.TryGetValue(relativePath, out string? digest) ||
                !string.Equals(hash.Compute(stream), digest, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return compared.Count == _digests.Count;
    }
}
