using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading.Tasks;
using CDPIUI.Shared.Basic.Filesystem;

namespace CDPIUI.Helper;

internal static class StoreLicenseLink
{
    private const string BrowserPrefix = "$OPENINBROWSER(";
    private const string RepositoryToken = "$GETSRDIR";
    private const string ItemsToken = "$GETCURRENTDIR";

    internal static Task OpenAsync(
        string? source, string repositoryRoot, string itemsRoot,
        Func<string, Task> openExternal, Action<string> openText)
    {
        if (string.IsNullOrWhiteSpace(source))
            return Task.CompletedTask;

        string target = source.Trim();
        bool browserOnly = target.StartsWith(BrowserPrefix, StringComparison.Ordinal);
        if (browserOnly)
        {
            if (!target.EndsWith(')'))
                return Task.CompletedTask;

            target = target[BrowserPrefix.Length..^1];
        }

        if (UrlOpenHelper.TryGetWebUri(target, out Uri? webUri))
            return openExternal(webUri.AbsoluteUri);

        if (!browserOnly && TryGetTextPath(target, repositoryRoot, itemsRoot, out string? textPath))
            openText(textPath);

        return Task.CompletedTask;
    }

    private static bool TryGetTextPath(
        string target, string repositoryRoot, string itemsRoot, [NotNullWhen(true)] out string? path)
    {
        path = null;
        string[] roots = [repositoryRoot, itemsRoot];
        if (target.StartsWith(RepositoryToken, StringComparison.OrdinalIgnoreCase))
        {
            if (!TryExpandRoot(target, RepositoryToken, repositoryRoot, out target))
                return false;
            roots = [repositoryRoot];
        }
        else if (target.StartsWith(ItemsToken, StringComparison.OrdinalIgnoreCase))
        {
            if (!TryExpandRoot(target, ItemsToken, itemsRoot, out target))
                return false;
            roots = [itemsRoot];
        }

        // Keep UNC and device paths out of the local-text route. Reject named streams as well.
        if (!Path.IsPathFullyQualified(target) || (target.Length > 1 && IsSeparator(target[0]) && IsSeparator(target[1])) ||
            target.AsSpan(Path.GetPathRoot(target)!.Length).Contains(':'))
            return false;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(target);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }

        if (!IsLicenseText(fullPath) || !TrustedPathValidator.IsInside(fullPath, roots) || !File.Exists(fullPath))
            return false;

        path = fullPath;
        return true;
    }

    private static bool TryExpandRoot(string target, string token, string root, out string path)
    {
        string relativePath = target[token.Length..];
        if (relativePath.StartsWith("()", StringComparison.Ordinal))
            relativePath = relativePath[2..];

        path = string.Empty;
        if (relativePath.Length == 0 || !IsSeparator(relativePath[0]))
            return false;

        path = Path.TrimEndingDirectorySeparator(root) + relativePath;
        return true;
    }

    private static bool IsSeparator(char character) => character is '/' or '\\';

    private static bool IsLicenseText(string path)
    {
        return Path.GetExtension(path).ToUpperInvariant() is ".TXT" or ".MD" ||
            Path.GetFileName(path).ToUpperInvariant() is "LICENSE" or "LICENCE" or "COPYING" or "NOTICE";
    }
}
