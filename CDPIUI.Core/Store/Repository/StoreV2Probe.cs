using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CDPIUI.Core.Store.Repository;

/// <summary>Runs a separate, test-only Store verification session without loading the normal Store.</summary>
public static class StoreV2Probe
{
    public const string Switch = "--verify-store-v2";
    private const int MaxToolOutputLength = 4 * 1024;

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 5 || args[0] != Switch ||
            !TryGetOrigin(args[3], out Uri? primary) ||
            !TryGetOrigin(args[4], out Uri? mirror) ||
            primary!.Host.Equals(mirror!.Host, StringComparison.OrdinalIgnoreCase) ||
            !IsSha256(args[2]))
        {
            return 2;
        }

        string? profile = null;
        FileStream? sessionLock = null;
        string? stagedCatalog = null;
        bool promoted = false;
        try
        {
            string pin = args[2].ToLowerInvariant();
            profile = GetProfilePath(pin, primary, mirror);
            Directory.CreateDirectory(profile);
            sessionLock = new FileStream(Path.Combine(profile, "session.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            stagedCatalog = Path.Combine(profile, Path.GetRandomFileName());
            using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(2));
            string response = await RunVerifierAsync(primary, mirror, Path.GetFullPath(args[1]), pin,
                Path.Combine(profile, "tuf"), stagedCatalog, deadline.Token).ConfigureAwait(false);
            byte[] catalog = await ReadCatalogAsync(stagedCatalog, deadline.Token).ConfigureAwait(false);
            string catalogPin = Convert.ToHexString(SHA256.HashData(catalog)).ToLowerInvariant();
            Uri source = ReadReceipt(response, primary, mirror, catalogPin);

            var pins = StoreV2AssetVerification.ReadPins(catalog);
            using HttpClient assetClient = StoreV2AssetVerification.CreateHttpClient();
            foreach (var asset in pins)
            {
                await StoreV2AssetVerification.VerifyAsync(assetClient, asset, deadline.Token)
                    .ConfigureAwait(false);
            }

            // Promote the exact file read by the asset verifier. The library's rollback state is
            // tracked independently, including authenticated newer metadata from failed attempts.
            deadline.Token.ThrowIfCancellationRequested();
            await File.WriteAllBytesAsync(stagedCatalog, catalog, deadline.Token).ConfigureAwait(false);
            File.Move(stagedCatalog, Path.Combine(profile, "verified-catalog.json"), overwrite: true);
            promoted = true;
            WriteReceipt(profile, new { status = "verified", origin = source.AbsoluteUri,
                bootstrapSha256 = pin, catalogSha256 = catalogPin, assetsVerified = pins.Length,
                observedUtc = DateTimeOffset.UtcNow });
            return 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                           HttpRequestException or JsonException or OperationCanceledException or
                                           Win32Exception or ArgumentException or
                                           InvalidDataException)
        {
            if (!promoted && sessionLock is not null && profile is not null)
            {
                try
                {
                    WriteReceipt(profile, new { status = "rejected", reason = exception.GetType().Name,
                        observedUtc = DateTimeOffset.UtcNow });
                }
                catch (Exception writeFailure) when (writeFailure is IOException or UnauthorizedAccessException)
                {
                    return 1;
                }
            }
            return promoted ? 3 : 1;
        }
        finally
        {
            if (stagedCatalog is not null)
            {
                try
                {
                    File.Delete(stagedCatalog);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // The generated filename is never the previous accepted catalog.
                }
            }
            sessionLock?.Dispose();
        }
    }

    internal static string GetProfilePath(string pin, Uri primary, Uri mirror)
    {
        string[] origins = [primary.AbsoluteUri, mirror.AbsoluteUri];
        Array.Sort(origins, StringComparer.Ordinal);
        string profileId = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(string.Join('\n', pin, origins[0], origins[1]))))
            .ToLowerInvariant();
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CDPIUI", "StoreV2Probe", profileId);
    }

    internal static bool TryGetOrigin(string value, out Uri? uri)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
            value.EndsWith('/'))
        {
            return true;
        }

        uri = null;
        return false;
    }

    internal static Uri ReadReceipt(string output, Uri primary, Uri mirror, string expectedHash)
    {
        using JsonDocument document = JsonDocument.Parse(output);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Expected a Store verification receipt.");
        }
        string? origin = null;
        string? hash = null;
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String)
            {
                throw new InvalidDataException("Expected text in the Store verification receipt.");
            }
            if (property.NameEquals("origin") && origin is null)
            {
                origin = property.Value.GetString();
            }
            else if (property.NameEquals("catalogSha256") && hash is null)
            {
                hash = property.Value.GetString();
            }
            else
            {
                throw new InvalidDataException("Unexpected field in the Store verification receipt.");
            }
        }

        if (hash == expectedHash && origin == primary.AbsoluteUri)
        {
            return primary;
        }
        if (hash == expectedHash && origin == mirror.AbsoluteUri)
        {
            return mirror;
        }
        throw new InvalidDataException("The Store verification receipt does not match the catalog or source.");
    }

    private static async Task<string> RunVerifierAsync(Uri primary, Uri mirror, string bootstrap, string pin,
        string state, string output, CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = new(Path.Combine(AppContext.BaseDirectory, "CDPIUI.StoreTuf.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        foreach (string value in new[] { "--primary", primary.AbsoluteUri, "--mirror", mirror.AbsoluteUri,
                     "--bootstrap", bootstrap, "--bootstrap-sha256", pin, "--state", state, "--output", output })
        {
            startInfo.ArgumentList.Add(value);
        }

        using Process process = Process.Start(startInfo)
            ?? throw new IOException("Cannot start the Store v2 verifier.");
        try
        {
            char[] chars = new char[MaxToolOutputLength + 1];
            int count = await process.StandardOutput.ReadBlockAsync(chars.AsMemory(), cancellationToken)
                .ConfigureAwait(false);
            if (count > MaxToolOutputLength)
            {
                throw new InvalidDataException("The Store verification receipt is too large.");
            }
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new InvalidDataException("Store v2 verification failed on both configured sources.");
            }
            return new string(chars, 0, count);
        }
        finally
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    // The verifier can exit between HasExited and Kill.
                }
                using CancellationTokenSource cleanupDeadline = new(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(cleanupDeadline.Token).ConfigureAwait(false);
            }
        }
    }

    private static async Task<byte[]> ReadCatalogAsync(string path, CancellationToken cancellationToken)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 or > StoreV2AssetVerification.MaxCatalogLength)
        {
            throw new InvalidDataException("The verified Store catalog has an invalid length.");
        }
        byte[] bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        if (stream.ReadByte() != -1)
        {
            throw new InvalidDataException("The verified Store catalog changed while reading.");
        }
        return bytes;
    }

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(Uri.IsHexDigit);

    private static void WriteReceipt<T>(string profile, T receipt)
    {
        string temporary = Path.Combine(profile, Path.GetRandomFileName());
        try
        {
            using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, receipt);
            }
            File.Move(temporary, Path.Combine(profile, "last-run.json"), overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
