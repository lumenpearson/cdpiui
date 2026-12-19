using System.Buffers;
using System.Collections.Immutable;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CDPIUI.Core.Store.Repository;

/// <summary>Reads authenticated Store v2 asset pins and checks supplier bytes without saving them.</summary>
internal static class StoreV2AssetVerification
{
    internal const int MaxCatalogLength = 4 * 1024 * 1024;
    private const int MaxRedirects = 1;
    private const int BufferSize = 64 * 1024;

    internal sealed record AssetPin(string StoreId, string Slot, Uri Url, long Size, string Sha256);

    internal static ImmutableArray<AssetPin> ReadPins(ReadOnlyMemory<byte> signedBytes)
    {
        if (signedBytes.Length is 0 or > MaxCatalogLength)
            throw new InvalidDataException("Invalid Store v2 catalog length.");

        try
        {
            using JsonDocument document = JsonDocument.Parse(signedBytes, new JsonDocumentOptions { MaxDepth = 32 });
            JsonElement root = document.RootElement;
            ValidatePropertyNames(root);
            if (!TryProperty(root, "schemaVersion", JsonValueKind.Number, out var version) ||
                !version.TryGetInt32(out int schemaVersion) || schemaVersion != 2 ||
                ReadString(root, "channel") is not ("test" or "stable") ||
                !TryProperty(root, "collections", JsonValueKind.Array, out _) ||
                !TryProperty(root, "packages", JsonValueKind.Array, out var packages) || packages.GetArrayLength() == 0)
            {
                throw new InvalidDataException("Expected a compiled Store v2 catalog.");
            }

            var pins = ImmutableArray.CreateBuilder<AssetPin>();
            var packageIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonElement package in packages.EnumerateArray())
            {
                string storeId = ReadString(package, "id");
                if (!Regex.IsMatch(storeId, @"\A[A-Z][A-Z0-9]{2,63}\z") || !packageIds.Add(storeId) ||
                    !TryProperty(package, "assets", JsonValueKind.Array, out var assets))
                {
                    throw new InvalidDataException("Invalid or duplicated Store v2 package.");
                }

                var slots = new HashSet<string>(StringComparer.Ordinal);
                foreach (JsonElement asset in assets.EnumerateArray())
                {
                    AssetPin pin = ReadPin(storeId, asset);
                    if (!slots.Add(pin.Slot))
                        throw new InvalidDataException($"Duplicate Store v2 asset slot in {storeId}.");

                    pins.Add(pin);
                }

                slots.Remove("annotation");
                if (!(slots.Count == 1 && slots.Contains("primary")) &&
                    (slots.Count == 0 || !Enumerable.Range(1, slots.Count).All(index => slots.Contains($"file-{index}"))))
                {
                    throw new InvalidDataException($"Missing or nonconsecutive Store v2 download slots in {storeId}.");
                }
            }

            return pins.ToImmutable();
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException("Invalid Store v2 catalog JSON.", exception);
        }
    }

    /// <summary>Creates the transport required by <see cref="VerifyAsync"/>.</summary>
    internal static HttpClient CreateHttpClient() => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
        UseDefaultCredentials = false,
    });

    /// <summary>Checks one asset with manual redirects and discards all downloaded bytes.</summary>
    internal static Task VerifyAsync(HttpClient client, AssetPin pin, CancellationToken cancellationToken) =>
        DownloadVerifiedAsync(client, pin, Stream.Null, cancellationToken);

    /// <summary>Streams one asset into a private destination. Consume the destination only after success.</summary>
    internal static async Task DownloadVerifiedAsync(
        HttpClient client, AssetPin pin, Stream destination, CancellationToken cancellationToken)
    {
        if (!IsPinnedSource(pin.Url) || pin.Size <= 0 || !IsSha256(pin.Sha256))
            throw new InvalidDataException("Invalid Store v2 asset pin.");

        Uri current = pin.Url;
        for (int redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            using HttpResponseMessage response = await client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

            if (response.RequestMessage?.RequestUri is Uri actual && actual != current)
                throw new InvalidDataException("The Store v2 transport followed an automatic redirect.");

            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                Uri? location = response.Headers.Location;
                if (redirects >= MaxRedirects || location is null ||
                    !Uri.TryCreate(current, location, out Uri? next) || !IsAllowedRedirect(pin.Url, current, next))
                {
                    throw new InvalidDataException("Unexpected Store v2 asset redirect.");
                }

                current = next;
                continue;
            }

            if (response.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException("Store v2 asset request did not return HTTP 200.", null, response.StatusCode);

            await VerifyBodyAsync(response.Content, pin, destination, cancellationToken).ConfigureAwait(false);
            return;
        }
    }

    private static AssetPin ReadPin(string storeId, JsonElement asset)
    {
        string slot = ReadString(asset, "slot");
        string type = ReadString(asset, "type");
        string version = ReadString(asset, "version");
        string urlText = ReadString(asset, "url");
        string fileName = ReadString(asset, "fileName");
        string digest = ReadString(asset, "sha256");
        if ((slot is not ("primary" or "annotation") && !Regex.IsMatch(slot, @"\Afile-[1-9][0-9]*\z")) ||
            (slot == "annotation") != (type == "xml") ||
            !Regex.IsMatch(version, @"\A[A-Za-z0-9][A-Za-z0-9._+\-]{0,127}\z") ||
            version.Equals("latest", StringComparison.OrdinalIgnoreCase) ||
            !IsFileType(type, fileName) || !IsSha256(digest) ||
            !TryProperty(asset, "size", JsonValueKind.Number, out var sizeElement) ||
            !sizeElement.TryGetInt64(out long size) || size <= 0 ||
            !Uri.TryCreate(urlText, UriKind.Absolute, out Uri? url) || !IsPinnedSource(url) ||
            Uri.UnescapeDataString(url.Segments[^1]) != fileName)
        {
            throw new InvalidDataException($"Invalid Store v2 asset pin in {storeId}.");
        }

        if (asset.TryGetProperty("publisherCertificateSha256", out JsonElement publisher) || type is "msi" or "elmsi")
        {
            if (publisher.ValueKind != JsonValueKind.String || !IsSha256(publisher.GetString()!))
                throw new InvalidDataException($"Invalid Store v2 publisher certificate pin in {storeId}.");
        }

        return new(storeId, slot, url, size, digest);
    }

    private static bool IsFileType(string type, string fileName)
    {
        if (fileName is "." or ".." || fileName.EndsWith('.') || fileName.EndsWith(' ') ||
            fileName.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0)
        {
            return false;
        }

        string extension = Path.GetExtension(fileName).ToLowerInvariant();
        return type switch
        {
            "archive" => extension == ".zip",
            "configpack" => extension == ".cdpiconfigpack",
            "signedzip" => extension == ".cdpisignedpack",
            "win32application" or "elmsi" => extension == ".exe",
            "msi" => extension == ".msi",
            "lst" => extension == ".lst",
            "raw" => extension is "" or ".txt",
            "xml" => extension == ".xml",
            _ => false,
        };
    }

    private static bool IsPinnedSource(Uri url)
    {
        if (!IsHttps(url) || url.Query.Length != 0 || url.OriginalString.Contains('?'))
            return false;

        string[] parts = Uri.UnescapeDataString(url.AbsolutePath).TrimStart('/').ToLowerInvariant().Split('/');
        if (parts.Any(part => part is "" or "." or ".." or "latest" or "heads" or "main" or "master" or
            "main.zip" or "master.zip" or "main.tar.gz" or "master.tar.gz"))
        {
            return false;
        }

        return url.IdnHost switch
        {
            "github.com" =>
                parts is [_, _, "releases", "download", _, _] ||
                (parts is [_, _, "archive", var archive] && archive.EndsWith(".zip") && IsCommit(archive[..^4])),
            "raw.githubusercontent.com" => parts.Length >= 4 && IsCommit(parts[2]),
            "gitlab.com" => IsGitLabDownload(parts),
            "download.microsoft.com" or "download.visualstudio.microsoft.com" or "gvcoder09.github.io" => true,
            _ => false,
        };
    }

    private static bool IsGitLabDownload(string[] parts)
    {
        int separator = Array.IndexOf(parts, "-");
        return separator >= 2 && (parts[(separator + 1)..] is ["releases", _, "downloads", _, ..] ||
            (parts[(separator + 1)..] is ["archive", var commit, _] && IsCommit(commit)));
    }

    private static bool IsAllowedRedirect(Uri source, Uri current, Uri next)
    {
        if (!IsHttps(next) || current.IdnHost != "github.com" || source.IdnHost != "github.com")
            return false;

        string[] sourceParts = source.AbsolutePath.TrimStart('/').Split('/');
        if (sourceParts is [_, _, "releases", "download", _, _])
            return (next.IdnHost is "release-assets.githubusercontent.com" or "objects.githubusercontent.com") &&
                next.AbsolutePath.StartsWith("/github-production-release-asset/", StringComparison.Ordinal);

        return sourceParts is [var owner, var repo, "archive", var zip] &&
            next.IdnHost == "codeload.github.com" && next.Query.Length == 0 &&
            next.AbsolutePath.Equals($"/{owner}/{repo}/zip/{zip[..^4]}", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHttps(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
        !uri.OriginalString.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) || character is '\\' or '#');

    private static bool IsCommit(string value) => value.Length == 40 && value.All(IsLowerHex);

    private static bool IsSha256(string value) => value.Length == 64 && value.All(IsLowerHex);

    private static bool IsLowerHex(char value) => value is >= '0' and <= '9' or >= 'a' and <= 'f';

    private static async Task VerifyBodyAsync(
        HttpContent content, AssetPin pin, Stream destination, CancellationToken cancellationToken)
    {
        if ((content.Headers.ContentLength is long declaredLength && declaredLength != pin.Size) ||
            content.Headers.ContentEncoding.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("Store v2 asset headers do not match the pin.");
        }

        using Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long remaining = pin.Size;
            while (remaining > 0)
            {
                int count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, BufferSize)), cancellationToken)
                    .ConfigureAwait(false);
                if (count == 0)
                    throw new InvalidDataException("Store v2 asset ended before its pinned length.");

                hash.AppendData(buffer, 0, count);
                await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                remaining -= count;
            }

            if (await stream.ReadAsync(buffer.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) != 0)
                throw new InvalidDataException("Store v2 asset exceeded its pinned length.");
            if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(pin.Sha256)))
                throw new InvalidDataException("Store v2 asset SHA-256 differs from the pin.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string ReadString(JsonElement element, string name)
    {
        if (!TryProperty(element, name, JsonValueKind.String, out JsonElement property) ||
            property.GetString() is not { Length: > 0 and <= 2048 } value || value.Any(char.IsControl))
        {
            throw new InvalidDataException($"Invalid Store v2 field {name}.");
        }

        return value;
    }

    private static bool TryProperty(JsonElement element, string name, JsonValueKind kind, out JsonElement property)
    {
        property = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out property) && property.ValueKind == kind;
    }

    private static void ValidatePropertyNames(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new InvalidDataException("Store v2 catalog has ambiguous JSON properties.");

                ValidatePropertyNames(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
                ValidatePropertyNames(item);
        }
    }
}
