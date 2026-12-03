using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CDPIUI.Shared.Basic.Filesystem;

/// <summary>
/// One dependency authorized by the signed manifest of an application update.
/// </summary>
public sealed record UpdatePackageDependency(Version Version, string Url, string CatalogSha256);

/// <summary>
/// The signed control data for an application update. The manifest is stored inside each layer,
/// so that layer's catalog authenticates the product, version, dependency identities and order.
/// </summary>
public sealed class UpdatePackageManifest
{
    public const int CurrentFormatVersion = 1;
    public const string FileName = UpdatePackageLayers.ManifestFileName;
    public const string ProductName = "CDPIUI";

    private const int MaximumDependencies = 1024;

    private UpdatePackageManifest(Version version, IReadOnlyList<UpdatePackageDependency> dependencies)
    {
        Version = version;
        Dependencies = dependencies;
    }

    public Version Version { get; }
    public IReadOnlyList<UpdatePackageDependency> Dependencies { get; }

    /// <summary>
    /// Reads the exact format emitted by make_patch.ps1. Unknown, missing or duplicate fields are
    /// rejected so no parser alias can change authenticated update decisions.
    /// </summary>
    public static UpdatePackageManifest Load(string layerDirectory)
    {
        string path = Path.Combine(layerDirectory, FileName);
        JObject root;
        try
        {
            root = LoadStrictObject(File.ReadAllText(path));
        }
        catch (JsonReaderException exception)
        {
            throw new InvalidDataException("The update manifest contains invalid JSON.", exception);
        }

        RequireProperties(root, "format_version", "product", "version", "dependencies");

        if (RequireInt32(root, "format_version") != CurrentFormatVersion)
            throw new InvalidDataException("The update manifest format is not supported.");
        if (!string.Equals(RequireString(root, "product"), ProductName, StringComparison.Ordinal))
            throw new InvalidDataException("The update manifest is for another product.");

        Version mainVersion = ParseCanonicalVersion(RequireString(root, "version"));
        if (root["dependencies"] is not JArray dependenciesElement)
            throw new InvalidDataException("The update manifest dependencies must be an array.");
        if (dependenciesElement.Count > MaximumDependencies)
            throw new InvalidDataException("The update manifest has too many dependencies.");

        var dependencies = new List<UpdatePackageDependency>();
        var urls = new HashSet<string>(StringComparer.Ordinal);
        var catalogDigests = new HashSet<string>(StringComparer.Ordinal);
        Version? previousVersion = null;
        foreach (JToken dependencyToken in dependenciesElement)
        {
            if (dependencyToken is not JObject dependencyElement)
                throw new InvalidDataException("An update dependency must be an object.");
            RequireProperties(dependencyElement, "url", "version", "catalog_sha256");

            string url = RequireString(dependencyElement, "url");
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidDataException("An update dependency URL is not absolute HTTPS.");

            Version version = ParseCanonicalVersion(RequireString(dependencyElement, "version"));
            if (previousVersion != null && version <= previousVersion)
                throw new InvalidDataException("Update dependency versions are not strictly increasing.");
            if (version >= mainVersion)
                throw new InvalidDataException("An update dependency is not older than the main update.");

            string catalogSha256 = RequireCanonicalSha256(
                RequireString(dependencyElement, "catalog_sha256"));
            if (!urls.Add(url) || !catalogDigests.Add(catalogSha256))
                throw new InvalidDataException("The update manifest repeats a dependency identity.");

            dependencies.Add(new UpdatePackageDependency(version, url, catalogSha256));
            previousVersion = version;
        }

        return new UpdatePackageManifest(mainVersion, dependencies.AsReadOnly());
    }

    /// <summary>
    /// Returns the signed dependency suffix needed by an installed version. Older dependencies
    /// are skipped, while their relative order remains exactly the order authorized by the signer.
    /// </summary>
    public IReadOnlyList<UpdatePackageDependency> GetRequiredDependencies(Version currentVersion)
    {
        if (currentVersion >= Version)
            throw new InvalidDataException("The installed version is not older than the update.");

        return Dependencies.Where(dependency => dependency.Version > currentVersion).ToList();
    }

    /// <summary>
    /// Binds a downloaded layer to the immutable catalog identity in the signed main manifest.
    /// The caller still verifies the catalog signature and its files before trusting layer data.
    /// </summary>
    public static void VerifyCatalogIdentity(
        string layerDirectory,
        UpdatePackageDependency expectedDependency)
    {
        string catalogPath = Path.Combine(layerDirectory, "catalog.cat");
        using FileStream catalog = File.OpenRead(catalogPath);
        using SHA256 sha256 = SHA256.Create();
        byte[] actualDigest = sha256.ComputeHash(catalog);
        byte[] expectedDigest = ParseSha256(expectedDependency.CatalogSha256);
        if (!actualDigest.SequenceEqual(expectedDigest))
            throw new InvalidDataException("An update dependency catalog does not match the signed manifest.");
    }

    /// <summary>
    /// Checks the final package after every layer catalog has been authenticated. The exact signed
    /// dependency suffix must precede the signed main layer, with no omission or reordering.
    /// </summary>
    public static void VerifyComposition(
        IReadOnlyList<string> layerDirectories,
        Version currentVersion)
    {
        if (layerDirectories.Count == 0)
            throw new InvalidDataException("The update package has no layers.");

        UpdatePackageManifest mainManifest = Load(layerDirectories[^1]);
        IReadOnlyList<UpdatePackageDependency> expectedDependencies =
            mainManifest.GetRequiredDependencies(currentVersion);
        if (layerDirectories.Count != expectedDependencies.Count + 1)
            throw new InvalidDataException("The update package does not contain the signed layer sequence.");

        for (int index = 0; index < expectedDependencies.Count; index++)
        {
            UpdatePackageDependency expected = expectedDependencies[index];
            string layerDirectory = layerDirectories[index];
            VerifyCatalogIdentity(layerDirectory, expected);

            UpdatePackageManifest dependencyManifest = Load(layerDirectory);
            if (dependencyManifest.Version != expected.Version)
                throw new InvalidDataException("An update dependency version does not match the signed manifest.");
        }
    }

    private static JObject LoadStrictObject(string json)
    {
        // Json.NET normally accepts comments. Reject them in a first pass, then use its duplicate
        // property error mode for the object model consumed below.
        using (var tokenReader = new JsonTextReader(new StringReader(json))
        {
            DateParseHandling = DateParseHandling.None,
            MaxDepth = 8,
        })
        {
            while (tokenReader.Read())
            {
                if (tokenReader.TokenType == JsonToken.Comment)
                    throw new InvalidDataException("The update manifest must not contain comments.");
            }
        }

        using var reader = new JsonTextReader(new StringReader(json))
        {
            DateParseHandling = DateParseHandling.None,
            MaxDepth = 8,
        };
        JToken root = JToken.ReadFrom(reader, new JsonLoadSettings
        {
            CommentHandling = CommentHandling.Ignore,
            DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error,
            LineInfoHandling = LineInfoHandling.Ignore,
        });
        if (reader.Read())
            throw new InvalidDataException("The update manifest has trailing content.");
        return root as JObject
            ?? throw new InvalidDataException("The update manifest root must be an object.");
    }

    private static void RequireProperties(JObject element, params string[] requiredNames)
    {
        var remaining = new HashSet<string>(requiredNames, StringComparer.Ordinal);
        foreach (JProperty property in element.Properties())
        {
            if (!remaining.Remove(property.Name))
                throw new InvalidDataException($"The update manifest field '{property.Name}' is unknown.");
        }
        if (remaining.Count != 0)
            throw new InvalidDataException($"The update manifest is missing field '{remaining.First()}'.");
    }

    private static string RequireString(JObject element, string name)
    {
        if (element[name] is not JValue value ||
            value.Type != JTokenType.String ||
            value.Value<string>() is not string text ||
            text.Length == 0)
            throw new InvalidDataException($"The update manifest field '{name}' must be a nonempty string.");
        return text;
    }

    private static int RequireInt32(JObject element, string name)
    {
        if (element[name] is not JValue value || value.Type != JTokenType.Integer)
            throw new InvalidDataException($"The update manifest field '{name}' must be an integer.");
        long number = value.Value<long>();
        if (number < int.MinValue || number > int.MaxValue)
            throw new InvalidDataException($"The update manifest field '{name}' must be an integer.");
        return (int)number;
    }

    private static Version ParseCanonicalVersion(string value)
    {
        if (!Version.TryParse(value, out Version? version) ||
            !string.Equals(version.ToString(), value, StringComparison.Ordinal))
            throw new InvalidDataException("The update manifest has a noncanonical version.");
        return version;
    }

    private static string RequireCanonicalSha256(string value)
    {
        if (value.Length != 64 || value.Any(character =>
            (character < '0' || character > '9') && (character < 'a' || character > 'f')))
            throw new InvalidDataException("The update manifest has a noncanonical SHA-256 digest.");
        return value;
    }

    private static byte[] ParseSha256(string value)
    {
        RequireCanonicalSha256(value);
        var digest = new byte[32];
        for (int index = 0; index < digest.Length; index++)
        {
            int high = HexValue(value[index * 2]);
            int low = HexValue(value[index * 2 + 1]);
            digest[index] = (byte)((high << 4) | low);
        }
        return digest;
    }

    private static int HexValue(char value) =>
        value <= '9' ? value - '0' : value - 'a' + 10;
}
