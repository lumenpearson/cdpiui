using CDPIUI.Shared.ConditionalLaunch;
using CDPIUI.TrayIcon.Helper;
using CDPIUI.TrayIcon.Helper.Basic;

namespace CDPIUI.TrayIcon.ConditionalLaunch;

/// <summary>
/// Runs conditional tasks, each one at most once at a time, and reports a completed run.
/// </summary>
internal sealed class ConditionalTaskRunner
{
    // The lock of the engine, which also guards the other state of the engine.
    private readonly object _sync;
    private readonly HashSet<string> _runningTasks = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _approvalNotices = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConditionalServiceConsent _consent;

    public ConditionalTaskRunner(object sync, ConditionalServiceConsent consent)
    {
        _sync = sync;
        _consent = consent;
    }

    // Called with the engine lock during snapshot replacement.
    public void ResetApprovalNotices(HashSet<string> unchangedTasks) =>
        _approvalNotices.RemoveWhere(id => !unchangedTasks.Contains(id));

    public void RunHighestPriority(IReadOnlyCollection<ConditionalTask> tasks)
    {
        var highestPriority = tasks.Max(task => (int)task.Priority);
        foreach (var task in tasks.Where(task => (int)task.Priority == highestPriority))
            _ = RunOnceAsync(task);
    }

    public async Task RunOnceAsync(ConditionalTask task, bool manual = false)
    {
        lock (_sync)
        {
            if (!_runningTasks.Add(task.Id))
                return;
        }

        try
        {
            Logger.Instance.CreateDebugLog(
                nameof(ConditionalLaunchEngine),
                $"Starting conditional task '{task.Name}' ({task.Id}).");
            var (approvalRequired, serviceFailed) = await ConditionalActionExecutor.ExecuteTaskAsync(task, _consent, manual);
            if (approvalRequired)
            {
                bool showNotice;
                lock (_sync)
                    showNotice = _approvalNotices.Add(task.Id) || manual;

                if (showNotice)
                {
                    NotifyHelper.ShowMessage(
                        LocaleHelper.GetLocaleString("ConditionalLaunchNotificationTitle"),
                        LocaleHelper.GetLocaleString("ConditionalServiceApprovalRequired"),
                        string.Empty);
                }
                return;
            }

            lock (_sync)
                _approvalNotices.Remove(task.Id);
            if (!serviceFailed)
            {
                Logger.Instance.CreateDebugLog(
                    nameof(ConditionalLaunchEngine),
                    $"Conditional task '{task.Name}' ({task.Id}) completed.");
            }
            if ((manual && serviceFailed) || SettingsManager.Instance.GetValueOrDefault<bool>(
                "NOTIFICATIONS",
                "conditionalLaunchActions",
                defaultValue: true))
            {
                string message = serviceFailed ? "ConditionalServiceStopFailed" : "ConditionalLaunchActionCompletedMessage";
                NotifyHelper.ShowMessage(
                    LocaleHelper.GetLocaleString("ConditionalLaunchNotificationTitle"),
                    string.Format(LocaleHelper.GetLocaleString(message), task.Name),
                    string.Empty);
            }
        }
        catch (Exception ex)
        {
            Logger.Instance.CreateErrorLog(
                nameof(ConditionalLaunchEngine),
                $"Task '{task.Name}' failed: {ex}");
        }
        finally
        {
            lock (_sync)
                _runningTasks.Remove(task.Id);
        }
    }
}
