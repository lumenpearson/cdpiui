using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using CDPIUI.Shared.Secrets;

namespace CDPIUI.Core.Store.Network;

/// <summary>
/// Store-only requests worker
/// </summary>
internal sealed class RequestWorker : IDisposable
{
    private readonly Lazy<HttpClient> _directClient;
    private readonly Lazy<HttpClient> _proxyClient;
    private readonly bool? _useStoreProxy;
    private readonly (string Url, string Key)? _proxyConfiguration;
    private int _disposed;

    // A client per request leaves a connection pool and sockets behind every time; the workers
    // created for single requests share these instead.
    private static readonly Lazy<HttpClient> SharedDirectClient = new(() => new HttpClient(CreateHandler(proxyEnable: false)));
    private static readonly Lazy<HttpClient> SharedProxyClient = new(() => new HttpClient(CreateHandler(proxyEnable: true)));

    public RequestWorker(HttpClient? client = null, bool? useStoreProxy = null)
    {
        _useStoreProxy = useStoreProxy;
        _directClient = client != null ? new(() => client) : SharedDirectClient;
        _proxyClient = client != null ? new(() => client) : SharedProxyClient;
    }

    internal RequestWorker(HttpClient client, string proxyUrl, string proxyKey)
        : this(client ?? throw new ArgumentNullException(nameof(client)), useStoreProxy: true)
    {
        _proxyConfiguration = (proxyUrl, proxyKey);
    }

    private static HttpClientHandler CreateHandler(bool proxyEnable)
    {
        return new HttpClientHandler { AllowAutoRedirect = !proxyEnable };
    }


    public async Task<HttpResponseMessage> GetAsync(
        string url,
        string? token = null,
        string authenticationScheme = "Bearer",
        bool useStoreUserAgent = false,
        RangeHeaderValue? range = null,
        HttpCompletionOption completionOption = HttpCompletionOption.ResponseHeadersRead,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        bool proxyEnable = _useStoreProxy ?? StoreProxyHelper.UseProxyForStoreConnections;
        using var request = CreateRequest(url, token, authenticationScheme, useStoreUserAgent, proxyEnable);
        request.Headers.Range = range;
        var client = proxyEnable ? _proxyClient.Value : _directClient.Value;
        return await client.SendAsync(request, completionOption, cancellationToken);
    }

    internal readonly record struct ResponseBudget(int MaxBytes, TimeSpan Timeout);

    private static readonly ResponseBudget RepositoryArchiveBudget = new(64 * 1024 * 1024, TimeSpan.FromMinutes(2));
    private static readonly ResponseBudget ReleaseJsonBudget = new(8 * 1024 * 1024, TimeSpan.FromSeconds(100));
    private static readonly TimeSpan ReadStallTimeout = TimeSpan.FromSeconds(60);

    // Check UTF-32 before UTF-16 because the LE preambles share their first two bytes.
    private static readonly Encoding[] ReleaseBomEncodings = [Encoding.UTF32, Encoding.Unicode, Encoding.BigEndianUnicode];

    public async Task<string> GetReleaseJsonAsync(
        string url,
        string? token = null,
        string authenticationScheme = "Bearer",
        bool useStoreUserAgent = false,
        ResponseBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ResponseBudget limits = budget ?? ReleaseJsonBudget;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(limits.Timeout);
        try
        {
            using var response = await GetAsync(url, token, authenticationScheme, useStoreUserAgent,
                completionOption: HttpCompletionOption.ResponseHeadersRead, cancellationToken: deadline.Token);
            response.EnsureSuccessStatusCode();

            ReadOnlyMemory<byte> body = await ReadReleaseBodyAsync(response.Content, limits.MaxBytes, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            string json = DecodeReleaseBody(body.Span, response.Content.Headers.ContentType?.CharSet);
            deadline.Token.ThrowIfCancellationRequested();
            return json;
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The Store release response exceeded its download deadline.", ex);
        }
    }

    private static async Task<ReadOnlyMemory<byte>> ReadReleaseBodyAsync(
        HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > maxBytes)
            throw ResponseTooLarge(maxBytes);

        using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var bytes = new byte[Math.Min(maxBytes, 4096)];
        int length = 0;
        while (length < maxBytes)
        {
            if (length == bytes.Length)
                Array.Resize(ref bytes, (int)Math.Min((long)bytes.Length * 2, maxBytes));

            int read = await ReadBodyChunkAsync(stream, bytes.AsMemory(length), stall, cancellationToken);
            if (read == 0)
                return bytes.AsMemory(0, length);
            length += read;
        }

        // At the limit one additional read distinguishes EOF from an oversized body.
        var probe = new byte[1];
        if (await ReadBodyChunkAsync(stream, probe, stall, cancellationToken) != 0)
            throw ResponseTooLarge(maxBytes);

        return bytes.AsMemory(0, length);
    }

    private static string DecodeReleaseBody(ReadOnlySpan<byte> body, string? charset)
    {
        if (body.IsEmpty)
            return string.Empty;

        // Match HttpContent.ReadAsStringAsync: a declared charset takes precedence over a BOM.
        Encoding encoding = Encoding.UTF8;
        if (charset is not null)
        {
            if (charset.Length > 2 && charset[0] == '"' && charset[^1] == '"')
                charset = charset[1..^1];
            try
            {
                encoding = Encoding.GetEncoding(charset);
            }
            catch (ArgumentException ex)
            {
                throw new InvalidOperationException("The Store response specifies an invalid character encoding.", ex);
            }
        }
        else
        {
            foreach (Encoding candidate in ReleaseBomEncodings)
            {
                if (body.StartsWith(candidate.Preamble))
                {
                    encoding = candidate;
                    break;
                }
            }
        }

        ReadOnlySpan<byte> preamble = encoding.Preamble;
        if (body.StartsWith(preamble))
            body = body[preamble.Length..];

        return encoding.GetString(body);
    }

    public Task DownloadFileAsync(
        string url,
        string destinationPath,
        Action<long, long, TimeSpan>? progress = null,
        string? token = null,
        string authenticationScheme = "Bearer",
        bool useStoreUserAgent = false,
        HttpCompletionOption completionOption = HttpCompletionOption.ResponseHeadersRead,
        CancellationToken cancellationToken = default) =>
        DownloadAsync(url, destinationPath, openDestination: null, progress, token, authenticationScheme,
            useStoreUserAgent, completionOption, cancellationToken);

    internal async Task DownloadComponentAssetAsync(
        string url,
        string destinationPath,
        ResponseBudget budget,
        Action<long, long, TimeSpan>? progress,
        CancellationToken cancellationToken,
        Func<Stream>? openDestination = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(budget.Timeout);
        try
        {
            await DownloadAsync(url, destinationPath, openDestination, progress, token: null, "Bearer",
                useStoreUserAgent: false, HttpCompletionOption.ResponseHeadersRead, deadline.Token, budget.MaxBytes);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The Store component asset exceeded its download deadline.", ex);
        }
    }

    // The caller owns the stream returned by the factory.
    internal async Task DownloadRepositoryArchiveAsync(
        string url,
        string destinationPath,
        Func<Stream> openDestination,
        string? token,
        bool useStoreUserAgent,
        ResponseBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ResponseBudget limits = budget ?? RepositoryArchiveBudget;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(limits.Timeout);
        try
        {
            await DownloadAsync(url, destinationPath, openDestination, progress: null, token, "Bearer",
                useStoreUserAgent, HttpCompletionOption.ResponseHeadersRead, deadline.Token, limits.MaxBytes);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The Store repository archive exceeded its download deadline.", ex);
        }
    }

    private async Task DownloadAsync(
        string url,
        string destinationPath,
        Func<Stream>? openDestination,
        Action<long, long, TimeSpan>? progress,
        string? token,
        string authenticationScheme,
        bool useStoreUserAgent,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken,
        long maxBytes = long.MaxValue)
    {
        using var response = await GetAsync(url, token, authenticationScheme, useStoreUserAgent,
            completionOption: completionOption, cancellationToken: cancellationToken);
        response.EnsureSuccessStatusCode();

        long totalBytes = response.Content.Headers.ContentLength ?? -1L;
        if (totalBytes > maxBytes)
            throw ResponseTooLarge(maxBytes);
        EnsureFreeSpace(destinationPath, totalBytes);
        using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        using var ownedStream = openDestination is null
            ? new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true)
            : null;
        Stream fileStream = ownedStream ?? openDestination!();
        var buffer = new byte[81920];
        long totalRead = 0;
        var stopwatch = Stopwatch.StartNew();
        var lastUpdate = stopwatch.Elapsed;

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        while (true)
        {
            long remaining = maxBytes - totalRead;
            int readSize = remaining < buffer.Length ? (int)remaining + 1 : buffer.Length;
            int read = await ReadBodyChunkAsync(contentStream, buffer.AsMemory(0, readSize), stall, cancellationToken);
            if (read == 0)
                break;
            if (read > remaining)
                throw ResponseTooLarge(maxBytes);

            await fileStream.WriteAsync(buffer, 0, read, cancellationToken);
            totalRead += read;

            var now = stopwatch.Elapsed;
            if ((now - lastUpdate).TotalSeconds >= 1 || totalRead == totalBytes)
            {
                progress?.Invoke(totalRead, totalBytes, now);
                lastUpdate = now;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    private static async ValueTask<int> ReadBodyChunkAsync(
        Stream source, Memory<byte> buffer, CancellationTokenSource stall, CancellationToken cancellationToken)
    {
        // With ResponseHeadersRead, the HttpClient timeout ends at the response headers.
        stall.CancelAfter(ReadStallTimeout);
        try
        {
            return await source.ReadAsync(buffer, stall.Token);
        }
        catch (OperationCanceledException ex) when (stall.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The download stopped: no data for {ReadStallTimeout.TotalSeconds} seconds.", ex);
        }
        finally
        {
            // The interval only covers the read. Keep the timer for the next chunk.
            stall.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }

    private static HttpRequestException ResponseTooLarge(long maxBytes) =>
        new(HttpRequestError.ConfigurationLimitExceeded, $"The Store response body exceeds its {maxBytes}-byte limit.");

    private static void EnsureFreeSpace(string destinationPath, long requiredBytes)
    {
        if (requiredBytes <= 0)
            return;
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(destinationPath));
            if (string.IsNullOrEmpty(root))
                return;
            var drive = new DriveInfo(root);
            if (drive.IsReady && drive.AvailableFreeSpace < requiredBytes)
                throw new IOException($"Not enough free space on {root}: {requiredBytes} bytes are needed, {drive.AvailableFreeSpace} are free.");
        }
        catch (ArgumentException)
        {
            // A network path or another root DriveInfo does not support: no check.
        }
    }

    private HttpRequestMessage CreateRequest(
        string url, string? token, string authenticationScheme, bool useStoreUserAgent, bool proxyEnable)
    {
        Uri sourceUri = RequireHttpsSource(url);
        (string proxyUrl, string proxyKey) = _proxyConfiguration ?? (Secret.ProxyURL, Secret.ProxyKey);

        var request = new HttpRequestMessage(HttpMethod.Get, proxyEnable ? CreateProxyUri(url, proxyUrl, proxyKey) : sourceUri);
        try
        {
            if (useStoreUserAgent)
                request.Headers.UserAgent.Add(new ProductInfoHeaderValue("CDPIUI_Components_Store", ApplicationInfo.Version));
            AddCredentials(request.Headers, sourceUri, proxyEnable, token, authenticationScheme, proxyKey);

            return request;
        }
        catch
        {
            request.Dispose();
            throw;
        }
    }

    internal static Uri RequireHttpsSource(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var sourceUri) || sourceUri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("The source URL must be an absolute HTTPS URL.", nameof(url));

        return sourceUri;
    }

    /// <summary>
    /// Adds the proxy key to a proxy request, or the repository token to a direct request.
    /// </summary>
    internal static void AddCredentials(
        HttpRequestHeaders headers, Uri source, bool viaProxy, string? token, string authenticationScheme, string proxyKey)
    {
        // The proxy fetches with a token of its own: a repository token in a proxy request
        // would only give the token to the proxy and its logs.
        if (viaProxy)
        {
            headers.Add("X-Key", proxyKey);
            return;
        }

        // The Store tokens are for the repository hosts only; a catalogue entry may point anywhere.
        if (!string.IsNullOrEmpty(token) && TokenHosts.Contains(source.Host))
            headers.Authorization = new AuthenticationHeaderValue(authenticationScheme, token);
    }

    private static readonly HashSet<string> TokenHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com", "api.github.com", "codeload.github.com", "raw.githubusercontent.com",
        "objects.githubusercontent.com", "gitlab.com",
    };

    private static Uri CreateProxyUri(string url, string proxyUrl, string proxyKey)
    {
        if (string.IsNullOrWhiteSpace(proxyKey))
            throw new InvalidOperationException("Secret.ProxyKey is not configured.");
        if (!Uri.TryCreate(proxyUrl, UriKind.Absolute, out var proxyUri) ||
            proxyUri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(proxyUri.UserInfo) ||
            !string.IsNullOrEmpty(proxyUri.Fragment))
            throw new InvalidOperationException("Secret.ProxyURL must be an absolute HTTPS fetch endpoint or server URL.");

        // Escaped: a form-style query parser reads an unescaped "+" of Base64 as a space.
        string encodedUrl = Uri.EscapeDataString(Convert.ToBase64String(Encoding.UTF8.GetBytes(url))
            .TrimEnd('='));
        var builder = new UriBuilder(proxyUri);
        if (builder.Path == "/")
            builder.Path = "/v1/fetch";
        string query = builder.Query.TrimStart('?');
        builder.Query = string.IsNullOrEmpty(query) ? $"u={encodedUrl}" : $"{query}&u={encodedUrl}";
        return builder.Uri;
    }

    // The clients are shared or owned by the caller, so only this worker is marked as disposed.
    public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
}
