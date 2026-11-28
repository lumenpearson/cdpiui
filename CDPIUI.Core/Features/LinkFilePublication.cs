using System.Diagnostics;

namespace CDPIUI.Core.Features;

internal static class LinkFilePublication
{
    // Return a new backup only when publication displaces an ordinary original file.
    internal static string? Publish(
        string linkPath,
        bool hasRecordedLink,
        Action<string> prepareLink,
        Action<string, string>? moveFile = null)
    {
        string destination = Path.GetFullPath(linkPath);
        string parent = Path.GetDirectoryName(destination)
            ?? throw new IOException($"The working link path '{destination}' must name a file.");
        string prepared = Path.Combine(parent, $".cdpiui.link-{Guid.NewGuid():N}");
        Action<string, string> move = moveFile ?? File.Move;
        prepareLink(prepared);

        bool cleanupPrepared = true;
        try
        {
            FileAttributes? attributes = ReadFileAttributes(destination);
            if (attributes is null)
            {
                move(prepared, destination);
                cleanupPrepared = false;
                return null;
            }

            bool keepAsBackup = !hasRecordedLink && (attributes.Value & FileAttributes.ReparsePoint) == 0;
            // Store text merges use the conventional .bak path for the original file.
            string retained = keepAsBackup
                ? destination + ".bak"
                : Path.Combine(parent, $".cdpiui.previous-{Guid.NewGuid():N}");
            // File.Move without overwrite leaves an existing backup in place.
            move(destination, retained);
            try
            {
                move(prepared, destination);
                cleanupPrepared = false;
            }
            catch (Exception publicationError)
            {
                try
                {
                    // A different entry at the destination must be left in place.
                    move(retained, destination);
                }
                catch (Exception rollbackError)
                {
                    cleanupPrepared = false;
                    throw new IOException(
                        $"Could not restore the previous entry at '{destination}'. " +
                        $"Check the retained entry '{retained}' and the prepared link '{prepared}'.",
                        new AggregateException(publicationError, rollbackError));
                }

                throw;
            }

            if (keepAsBackup)
                return retained;

            TryRemoveTemporaryLink(retained);
            return null;
        }
        finally
        {
            if (cleanupPrepared)
                TryRemoveTemporaryLink(prepared);
        }
    }

    private static FileAttributes? ReadFileAttributes(string path)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.Directory) != 0)
                throw new IOException($"The working link path '{path}' is a directory.");

            return attributes;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private static void TryRemoveTemporaryLink(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Could not remove temporary link '{path}': {ex.Message}");
        }
    }
}
