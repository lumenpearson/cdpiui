using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace CDPIUI.AddOns.ConfigShare;

/// <summary>Writes one set of resource files within its per-file and aggregate output limits.</summary>
internal sealed class ConfigShareResourceWriter(
    long maxEntryBytes,
    long maxTotalBytes,
    IReadOnlyDictionary<string, string> replacements)
{
    private static readonly Encoding OutputEncoding = new UTF8Encoding(false);
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(5);
    private long _totalBytes;
    private Regex? _pattern;

    private long RemainingBytes => Math.Min(maxEntryBytes, maxTotalBytes - _totalBytes);

    internal void AccountUnchanged(long length)
    {
        if (length > RemainingBytes)
            throw OutputTooLarge();
        _totalBytes += length;
    }

    internal void CopyUnchanged(string source, string destination)
    {
        using var input = File.OpenRead(source);
        AccountUnchanged(input.Length);
        File.Copy(source, destination, overwrite: false);
    }

    internal void Rewrite(string source, string destination, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string text = ReadSource(source);
        cancellationToken.ThrowIfCancellationRequested();
        using var output = File.Create(destination);
        long limit = RemainingBytes;
        long bytesWritten = 0;
        Encoder encoder = OutputEncoding.GetEncoder();
        byte[] buffer = new byte[8192];

        int position = 0;
        if (replacements.Count > 0)
        {
            _pattern ??= new Regex(ConfigShareService.ReferencePattern(replacements),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
            var matches = _pattern.EnumerateMatches(text);
            var searchTime = Stopwatch.StartNew();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool found = matches.MoveNext();
                searchTime.Stop();
                // The enumerator restarts the regex timeout for each search. Also bound their sum.
                if (searchTime.Elapsed > MatchTimeout)
                    throw new RegexMatchTimeoutException(text, _pattern.ToString(), MatchTimeout);
                if (!found)
                    break;

                var match = matches.Current;
                Write(text.AsSpan(position, match.Index - position));
                Write(replacements[text.Substring(match.Index, match.Length)]);
                position = match.Index + match.Length;
                searchTime.Start();
            }
        }
        Write(text.AsSpan(position), flush: true);
        _totalBytes += bytesWritten;

        void Write(ReadOnlySpan<char> value, bool flush = false)
        {
            bool completed;
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                encoder.Convert(value, buffer, flush, out int charsUsed, out int bytesUsed, out completed);
                if (bytesUsed > limit - bytesWritten)
                    throw OutputTooLarge();
                output.Write(buffer.AsSpan(0, bytesUsed));
                bytesWritten += bytesUsed;
                value = value[charsUsed..];
            }
            while (!completed);
        }
    }

    private string ReadSource(string source)
    {
        using var input = File.OpenRead(source);
        if (input.Length > maxEntryBytes)
            throw OutputTooLarge();
        using var reader = new StreamReader(input, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static ConfigShareException OutputTooLarge() =>
        new("SHARE_TOO_LARGE", "A resource exceeds the output size limit.");
}
