using System.Text;
using CDPIUI.Core.System;

namespace CDPIUI.AddOns.ConfigImport;

internal sealed record ConfigImportInputLimits(int FileBytes, int TotalBytes, int Files, int DecodedCodeUnits)
{
    internal static ConfigImportInputLimits Default { get; } = new(
        FileBytes: 1024 * 1024,
        TotalBytes: 8 * 1024 * 1024,
        Files: 128,
        DecodedCodeUnits: 4 * 1024 * 1024);
}

/// <summary>Reads text and scripts under a single preview budget.</summary>
internal sealed class ConfigImportInputReader(ConfigImportInputLimits limits)
{
    private static readonly Encoding Utf32BigEndian = new UTF32Encoding(bigEndian: true, byteOrderMark: true);

    // Keep distinct paths separate on filesystems that allow case-sensitive names.
    private readonly Dictionary<string, string> _sourceText = new(StringComparer.Ordinal);
    private long _totalBytes;
    private int _files;
    private int _decodedCodeUnits;

    // A selected source has one snapshot for matching and parsing. Each new selection still
    // uses the operation's cumulative counters, even if a path appears twice in the selection.
    public void StartSource() => _sourceText.Clear();

    public string ReadText(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (_sourceText.TryGetValue(fullPath, out string? text))
            return text;

        using var content = new MemoryStream();
        ReadBytes(fullPath, content);
        ReadOnlySpan<byte> bytes = content.GetBuffer().AsSpan(0, checked((int)content.Length));
        bool isJson = Path.GetExtension(fullPath).Equals(".json", StringComparison.OrdinalIgnoreCase);
        Encoding encoding = isJson ? DetectJsonEncoding(bytes) : BatchFileEncoding.Detect(bytes);
        if (isJson && bytes.StartsWith(encoding.Preamble))
            bytes = bytes[encoding.Preamble.Length..];

        int codeUnits = encoding.GetCharCount(bytes);
        if (codeUnits > limits.DecodedCodeUnits - _decodedCodeUnits)
            throw new ConfigImportInputLimitException(fullPath);

        _decodedCodeUnits = checked(_decodedCodeUnits + codeUnits);
        text = encoding.GetString(bytes);
        if (!isJson)
            text = text.TrimStart('\uFEFF');
        _sourceText.Add(fullPath, text);
        return text;
    }

    private void ReadBytes(string path, MemoryStream content)
    {
        if (_files >= limits.Files)
            throw new ConfigImportInputLimitException(path);

        // Disable FileStream buffering so the requested byte count also bounds underlying reads.
        using var input = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.SequentialScan);
        _files = checked(_files + 1);
        int remaining = checked((int)Math.Min(limits.FileBytes, limits.TotalBytes - _totalBytes));
        if (remaining < 0)
            throw new ConfigImportInputLimitException(path);

        Span<byte> buffer = stackalloc byte[4096];
        while (true)
        {
            // One extra byte distinguishes an input exactly at the limit from a larger input.
            int bytesToRead = Math.Min(remaining, buffer.Length - 1) + 1;
            int read = input.Read(buffer[..bytesToRead]);
            if (read == 0)
                return;

            _totalBytes = checked(_totalBytes + read);
            if (read > remaining)
                throw new ConfigImportInputLimitException(path);

            remaining -= read;
            content.Write(buffer[..read]);
        }
    }

    // Match File.ReadAllText's BOM detection for JSON. UTF-32 LE must be checked before UTF-16 LE.
    private static Encoding DetectJsonEncoding(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Encoding.UTF32.Preamble))
            return Encoding.UTF32;
        if (bytes.StartsWith(Utf32BigEndian.Preamble))
            return Utf32BigEndian;
        if (bytes.StartsWith(Encoding.Unicode.Preamble))
            return Encoding.Unicode;
        if (bytes.StartsWith(Encoding.BigEndianUnicode.Preamble))
            return Encoding.BigEndianUnicode;
        return Encoding.UTF8;
    }
}
