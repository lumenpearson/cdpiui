using System.Text.Json;
using CDPIUI.Core.Store.Network;
using CDPIUI.Shared.Basic.Filesystem;

namespace CDPIUI.Core.Store.Repository;

/// <summary>Stages the first approved archive in the explicit Store v2 test profile.</summary>
internal static class StoreV2ArchiveInstall
{
    private const string FirstPackageId = "CSBIHA024";
    private const string ExecutableName = "ciadpi.exe";

    internal sealed record Selection(StoreV2AssetVerification.AssetPin Pin, string Version);

    internal static Selection ReadSelection(ReadOnlyMemory<byte> signedBytes, string itemId)
    {
        var pins = StoreV2AssetVerification.ReadPins(signedBytes);
        using JsonDocument document = JsonDocument.Parse(signedBytes);
        JsonElement catalog = document.RootElement;
        if (itemId != FirstPackageId || ReadString(catalog, "channel") != "stable" ||
            catalog.GetProperty("collections").GetArrayLength() != 0 ||
            catalog.GetProperty("packages").GetArrayLength() != 1 ||
            pins.Length != 1 || pins[0].StoreId != itemId || pins[0].Slot != "primary")
        {
            throw new InvalidDataException("This test path accepts only the initial stable Store v2 selection.");
        }

        JsonElement package = catalog.GetProperty("packages")[0];
        JsonElement asset = package.GetProperty("assets")[0];
        if (ReadString(package, "kind") != "component" ||
            !package.TryGetProperty("license", out JsonElement license) ||
            ReadString(license, "review") != "reviewed" ||
            !TryGetArray(package, "dependencies", 0, out _) ||
            !TryGetArray(package, "platforms", 1, out JsonElement platforms) ||
            platforms[0].ValueKind != JsonValueKind.String ||
            platforms[0].GetString() != "windows-x64" ||
            !TryGetArray(package, "actions", 1, out JsonElement actions) ||
            ReadString(actions[0], "kind") != "register-component" ||
            ReadString(actions[0], "executable") != ExecutableName ||
            actions[0].EnumerateObject().Count() != 2 ||
            ReadString(asset, "type") != "archive" || asset.TryGetProperty("archiveRoot", out _))
        {
            throw new InvalidDataException("Unsupported Store v2 archive or component action.");
        }

        return new Selection(pins[0], ReadString(asset, "version"));
    }

    internal static async Task<string> StageAsync(
        string profile, string catalogSha256, ReadOnlyMemory<byte> catalog, Selection selection,
        DateTimeOffset expiresUtc, TimeProvider clock, CancellationToken cancellationToken,
        Func<StoreV2AssetVerification.AssetPin, string, CancellationToken, Task<bool>> download)
    {
        RequireFresh(expiresUtc, clock);
        cancellationToken.ThrowIfCancellationRequested();
        string destination = Path.Combine(profile, "Archives", catalogSha256, selection.Pin.StoreId);
        ArchivePaths.EnsureNoReparsePoints(profile, destination);
        if (Path.Exists(destination))
        {
            throw new IOException("This catalog and package already have a staged archive.");
        }

        using StoreFirstInstallStage stage = new(destination);
        string folder = stage.CreateStagingDirectory();
        string files = Path.Combine(folder, "files");
        Directory.CreateDirectory(files);
        if (!await download(selection.Pin, files, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidDataException("The selected Store v2 archive was rejected.");
        }

        string executable = Path.Combine(files, ExecutableName);
        ArchivePaths.EnsureNoReparsePoints(files, executable);
        if (!File.Exists(executable) || new FileInfo(executable).Length == 0)
        {
            throw new InvalidDataException("The selected archive does not contain its declared executable.");
        }

        await File.WriteAllBytesAsync(Path.Combine(folder, "catalog-v2.json"), catalog.ToArray(),
            cancellationToken).ConfigureAwait(false);
        if (!stage.PublishUnlessCancelled(cancellationToken, () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                RequireFresh(expiresUtc, clock);
            }))
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
        return Path.GetRelativePath(profile, destination);
    }

    internal static async Task<bool> DownloadAsync(
        StoreV2AssetVerification.AssetPin pin, string directory, CancellationToken cancellationToken)
    {
        using var worker = new DownloadWorker("StoreV2Archive", cancellationToken,
            Path.GetDirectoryName(directory)!, new RequestWorker(useStoreProxy: false), logger: null);
        return await worker.DownloadVerifiedArchiveAsync(pin, directory).ConfigureAwait(false);
    }

    internal static void RequireFresh(DateTimeOffset expiresUtc, TimeProvider clock)
    {
        if (expiresUtc <= clock.GetUtcNow())
        {
            throw new InvalidDataException("The verified Store metadata has expired.");
        }
    }

    private static string ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out JsonElement value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString()! : string.Empty;

    private static bool TryGetArray(JsonElement element, string property, int size, out JsonElement array) =>
        element.TryGetProperty(property, out array) &&
        array.ValueKind == JsonValueKind.Array && array.GetArrayLength() == size;
}
