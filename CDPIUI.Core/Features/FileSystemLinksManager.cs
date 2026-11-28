using System.Diagnostics;
using System.Runtime.InteropServices;
using CDPIUI.Core.Basic;
using CDPIUI.Shared.Models;

namespace CDPIUI.Core.Features;

public static class FileSystemLinksManager
{
    public static string? IsFileLinked(string itemId, string fileName)
    {
        try
        {
            string filePath = SettingsManager.Instance.GetValue<string>(
                ["HARDLINKS", itemId, fileName], "targetFile", raiseExceptionIfNotExits: true);
            return filePath == "NaN" ? null : filePath;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static async Task<OperationResultModel<EmptyResult>> CreateSymbolicLinkForItemId(
        string itemId,
        string linkFrom,
        string linkTo)
    {
        try
        {
            ReplaceWithLink(itemId, linkTo, temporaryPath => File.CreateSymbolicLink(temporaryPath, linkFrom));
            SettingsManager.Instance.SetValue(
                ["HARDLINKS", itemId, linkTo], "targetFile", linkFrom);

            return OperationResultModel<EmptyResult>.SuccessResult();
        }
        catch (Exception ex)
        {
            return OperationResultModel<EmptyResult>.FailureResult(new()
            {
                ErrorCode = ErrorsHelper.Convertor.GetPrettyErrorCode("SOFTLINK", ex),
                FriendlyDescription = ex.Message,
            });
        }
        finally
        {
            await Task.CompletedTask;
        }
    }

    public static async Task<OperationResultModel<EmptyResult>> RemoveLinkForItemId(
        string itemId,
        string linkFrom,
        string linkTo)
    {
        try
        {
            Debug.WriteLine($">>> {linkTo} {itemId}");
            string? backupFile = SettingsManager.Instance.GetValue<string>(
                ["HARDLINKS", itemId, linkTo], "backupFile");
            bool hadOriginal = !string.IsNullOrEmpty(backupFile) && backupFile != "NaN";
            if (hadOriginal)
            {
                string? retained = LinkFileRestoration.Restore(backupFile!, linkTo);
                if (retained is not null)
                {
                    try
                    {
                        File.Delete(retained);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Trace.TraceWarning($"Original file restored. Could not remove retained link '{retained}': {ex.Message}");
                    }
                }
            }
            else
            {
                File.Delete(linkTo);
            }

            SettingsManager.Instance.SetValue(["HARDLINKS", itemId, linkTo], "backupFile", "NaN");
            SettingsManager.Instance.SetValue(["HARDLINKS", itemId, linkTo], "targetFile", "NaN");

            return OperationResultModel<EmptyResult>.SuccessResult();
        }
        catch (Exception ex)
        {
            return OperationResultModel<EmptyResult>.FailureResult(new()
            {
                ErrorCode = ErrorsHelper.Convertor.GetPrettyErrorCode("SOFTLINK", ex),
                FriendlyDescription = ex.Message,
            });
        }
        finally
        {
            await Task.CompletedTask;
        }
    }

    public static async Task<OperationResultModel<EmptyResult>> CreateHardLinkForItemId(
        string itemId,
        string linkFrom,
        string linkTo)
    {
        try
        {
            ReplaceWithLink(itemId, linkTo, temporaryPath =>
            {
                // Fails, for example, between two volumes; that was reported as success.
                if (!CreateHardLink(temporaryPath, linkFrom, nint.Zero))
                    throw new global::System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            });
            SettingsManager.Instance.SetValue(
                ["HARDLINKS", itemId, linkTo], "targetFile", linkFrom);

            return OperationResultModel<EmptyResult>.SuccessResult();
        }
        catch (Exception ex)
        {
            return OperationResultModel<EmptyResult>.FailureResult(new()
            {
                ErrorCode = ErrorsHelper.Convertor.GetPrettyErrorCode("SOFTLINK", ex),
                FriendlyDescription = ex.Message,
            });
        }
        finally
        {
            await Task.CompletedTask;
        }
    }

    private static void ReplaceWithLink(string itemId, string linkTo, Action<string> createLink)
    {
        bool hasRecordedLink = IsFileLinked(itemId, linkTo) is not null;
        string? originalBackup = LinkFilePublication.Publish(linkTo, hasRecordedLink, createLink);
        if (originalBackup is not null)
            SettingsManager.Instance.SetValue(["HARDLINKS", itemId, linkTo], "backupFile", originalBackup);
    }

    #region WINAPI

    [DllImport("Kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateHardLink
    (
        string lpFileName,
        string lpExistingFileName,
        nint lpSecurityAttributes
    );

    enum SymbolicLink
    {
        File = 0,
        Directory = 1
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CreateSymbolicLink(
        string lpSymlinkFileName,
        string lpTargetFileName,
        SymbolicLink dwFlags
    );



    #endregion
}
