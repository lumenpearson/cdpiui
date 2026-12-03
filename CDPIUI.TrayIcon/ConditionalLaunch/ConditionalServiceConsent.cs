using System.Security.Cryptography;
using System.Text.Json;
using CDPIUI.Shared.ConditionalLaunch;

namespace CDPIUI.TrayIcon.ConditionalLaunch;

internal sealed record ConditionalServiceApproval(string DesktopUserSid, Guid TaskId, string Fingerprint);

internal enum ConditionalServiceResult
{
    Stopped,
    ApprovalRequired,
    Failed,
}

internal sealed class ConditionalServiceConsent(
    Func<string?> desktopUser,
    Func<ConditionalTask, bool> isCurrent,
    Func<ConditionalServiceApproval, bool> hasApproval,
    Func<ConditionalTask, ConditionalServiceApproval, bool> saveApproval,
    Func<ConditionalTask, Task<bool>> confirm,
    Func<Func<bool>, Task<bool>> stop)
{
    public async Task<ConditionalServiceResult> StopAsync(ConditionalTask task, bool manual)
    {
        ConditionalServiceApproval? approval = CreateApproval(desktopUser(), task);
        if (approval == null || (!manual && !task.IsEnabled) || !isCurrent(task))
            return ConditionalServiceResult.ApprovalRequired;

        bool IsCurrent() => (manual || task.IsEnabled) && approval == CreateApproval(desktopUser(), task) && isCurrent(task);
        bool CanStop() => IsCurrent() && hasApproval(approval);

        if (!CanStop())
        {
            if (!manual || !await confirm(task) || !IsCurrent() || !saveApproval(task, approval))
                return ConditionalServiceResult.ApprovalRequired;
        }

        if (!CanStop())
            return ConditionalServiceResult.ApprovalRequired;
        if (await stop(CanStop))
            return ConditionalServiceResult.Stopped;
        return CanStop() ? ConditionalServiceResult.Failed : ConditionalServiceResult.ApprovalRequired;
    }

    internal static ConditionalServiceApproval? CreateApproval(string? desktopUserSid, ConditionalTask task)
    {
        if (string.IsNullOrEmpty(desktopUserSid) || !Guid.TryParse(task.Id, out Guid taskId))
            return null;

        string? fingerprint = Fingerprint(task);
        return fingerprint == null ? null : new ConditionalServiceApproval(desktopUserSid, taskId, fingerprint);
    }

    internal static string? Fingerprint(ConditionalTask task)
    {
        if (string.IsNullOrEmpty(task.FilePath) ||
            !task.Actions.Any(action => action.Type == ConditionalActionType.StopNetworkService))
            return null;

        // Keep list order, including parameter order, because it affects the executor.
        // The policy version also distinguishes consent for a future change in the operation.
        byte[] snapshot = JsonSerializer.SerializeToUtf8Bytes(new
        {
            PolicyVersion = 1,
            Source = Path.GetFullPath(task.FilePath).ToUpperInvariant(),
            task.Version,
            task.Name,
            task.IsEnabled,
            task.StopAfterError,
            task.Priority,
            task.Triggers,
            task.Actions,
        });
        return Convert.ToHexString(SHA256.HashData(snapshot));
    }
}
