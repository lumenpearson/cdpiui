namespace CDPIUI.Core.Features;

internal static class LinkFileRestoration
{
    // The caller may discard the retained entry only after this method returns.
    internal static string? Restore(string backupPath, string linkPath, Action<string, string>? moveFile = null)
    {
        string backup = Path.GetFullPath(backupPath);
        string link = Path.GetFullPath(linkPath);
        if (string.Equals(backup, link, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The original backup and the working link must have different paths.");

        if (!File.Exists(backup))
            throw new FileNotFoundException($"The original backup '{backup}' could not be found.", backup);

        Action<string, string> move = moveFile ?? File.Move;
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(link);
        }
        catch (FileNotFoundException)
        {
            move(backup, link);
            return null;
        }

        if ((attributes & FileAttributes.Directory) != 0)
            throw new IOException($"The working link path '{link}' is a directory.");

        string retained = Path.Combine(Path.GetDirectoryName(link)!, $".cdpiui.previous-{Guid.NewGuid():N}");
        move(link, retained);
        try
        {
            move(backup, link);
        }
        catch (Exception publicationError)
        {
            try
            {
                // The non-overwriting move preserves any entry now at the link path.
                move(retained, link);
            }
            catch (Exception rollbackError)
            {
                throw new IOException(
                    $"Could not restore the working link '{link}'. " +
                    $"Check the retained link '{retained}' and the original backup '{backup}'.",
                    new AggregateException(publicationError, rollbackError));
            }

            throw;
        }

        return retained;
    }
}
