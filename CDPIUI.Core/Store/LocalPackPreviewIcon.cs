using CDPIUI.Shared.Basic.Filesystem;

namespace CDPIUI.Core.Store;

internal static class LocalPackPreviewIcon
{
    private const string AssetsUri = "ms-appx:///Assets/";
    internal const string DefaultUri = AssetsUri + "Store/empty.png";

    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".ico", ".bmp", ".gif"];

    internal static string? GetPackImagePath(string packDirectory, string? icon)
    {
        string? relativePath = GetArgument(icon, "$DYNAMICIMAGE(")?.Replace('\\', '/');
        if (relativePath is null || relativePath.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !IsImage(relativePath))
        {
            return null;
        }

        try
        {
            return ArchivePaths.TryGetDestination(packDirectory, relativePath, out string path) ? path : null;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    internal static string GetBundledImageUri(string? icon)
    {
        string? relativePath = icon?.StartsWith(AssetsUri, StringComparison.OrdinalIgnoreCase) == true
            ? icon[AssetsUri.Length..]
            : GetArgument(icon, "$STATICIMAGE(");
        if (relativePath is null || !IsImage(relativePath))
            return DefaultUri;

        string[] segments = relativePath.Replace('\\', '/').Split('/').Where(segment => segment != ".").ToArray();
        if (segments.Any(segment =>
            segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ') ||
            segment.Any(character => !char.IsLetterOrDigit(character) && character is not ('.' or '_' or '-' or ' '))))
        {
            return DefaultUri;
        }

        return AssetsUri + string.Join('/', segments);
    }

    private static bool IsImage(string path) =>
        ImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private static string? GetArgument(string? icon, string prefix) =>
        icon?.StartsWith(prefix, StringComparison.Ordinal) == true && icon.EndsWith(')')
            ? icon[prefix.Length..^1]
            : null;
}
