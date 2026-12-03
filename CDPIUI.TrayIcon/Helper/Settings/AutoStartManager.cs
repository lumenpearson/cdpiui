using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CDPIUI.Shared.Security;
using CDPIUI.TrayIcon.Helper.Basic;
using Microsoft.Win32.TaskScheduler;

namespace CDPIUI.TrayIcon.Helper;

public static class AutoStartManager
{
    internal const string TaskName = "CDPIUI_Autostart";

    private const string AutorunArgument = "--autorun";

    // The task change at startup runs on a pool thread; a pipe request must not interleave with it.
    private static readonly object SyncRoot = new object();

    public static bool AddToAutorun()
    {
        try
        {
            string? executablePath = Environment.ProcessPath;
            if (executablePath == null)
                return false;

            // The task starts the launcher, which removes the .NET variables of the user
            // profile before it starts the tray.
            string launcherPath = GetLauncherPath(executablePath);
            if (!File.Exists(launcherPath))
            {
                Logger.Instance.CreateErrorLog(nameof(AutoStartManager), $"Autorun error: {launcherPath} does not exist.");
                return false;
            }
            string applicationDirectory = Path.GetDirectoryName(executablePath)!;
            if (!PrivilegedPathTrust.IsProtectedApplicationDirectory(
                applicationDirectory, launcherPath, executablePath))
            {
                Logger.Instance.CreateErrorLog(nameof(AutoStartManager),
                    "Autorun error: the desktop user can change the elevated application path.");
                return false;
            }

            lock (SyncRoot)
            using (TaskService taskService = new TaskService())
            {
                Microsoft.Win32.TaskScheduler.Task existingTask = taskService.GetTask(TaskName);
                if (existingTask != null)
                {
                    taskService.RootFolder.DeleteTask(TaskName);
                }

                TaskDefinition taskDefinition = taskService.NewTask();
                taskDefinition.RegistrationInfo.Description = LocaleHelper.GetLocaleString("AutorunTaskDescription");
                taskDefinition.RegistrationInfo.Author = "CDPI UI Tray Icon";

                LogonTrigger trigger = new LogonTrigger
                {
                    UserId = System.Security.Principal.WindowsIdentity.GetCurrent().Name,
                };
                taskDefinition.Triggers.Add(trigger);

                taskDefinition.Actions.Add(new ExecAction(launcherPath,
                    ElevatedLauncherCommand.GetArguments(ElevatedLauncherCommand.TrayTarget, AutorunArgument),
                    applicationDirectory));

                taskDefinition.Principal.RunLevel = TaskRunLevel.Highest;

                taskDefinition.Principal.UserId = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
                taskDefinition.Principal.LogonType = TaskLogonType.InteractiveToken;

                taskDefinition.Settings.DisallowStartIfOnBatteries = false;
                taskDefinition.Settings.StopIfGoingOnBatteries = false;

                taskDefinition.Settings.ExecutionTimeLimit = TimeSpan.Zero;

                taskService.RootFolder.RegisterTaskDefinition(TaskName, taskDefinition);
            }
            return true;
        }
        catch (Exception ex)
        {
            Logger.Instance.CreateErrorLog(nameof(AutoStartManager), $"Autorun error: {ex.Message}");
        }
        return false;
    }

    /// <summary>
    /// Disables unsafe targets left by an earlier release and moves the current protected
    /// installation's legacy tray action to the launcher.
    /// </summary>
    public static void RepairRegisteredTask()
    {
        try
        {
            string? trayPath = Environment.ProcessPath;
            string? directory = Path.GetDirectoryName(trayPath);
            if (string.IsNullOrEmpty(trayPath) || string.IsNullOrEmpty(directory))
                return;

            string launcherPath = GetLauncherPath(trayPath);
            if (!PrivilegedPathTrust.IsProtectedApplicationDirectory(directory, launcherPath, trayPath))
                return;

            lock (SyncRoot)
            using (TaskService taskService = new TaskService())
            using (Microsoft.Win32.TaskScheduler.Task? task = taskService.GetTask(TaskName))
            {
                if (task == null || !task.Enabled)
                    return;

                ActionCollection actions = task.Definition.Actions;
                if (actions.Count != 1 || actions[0] is not ExecAction action ||
                    !TryGetProtectedTaskTarget(action.Path, out string target))
                {
                    task.Enabled = false;
                    Logger.Instance.CreateWarningLog(nameof(AutoStartManager),
                        "Disabled an existing autorun task with an unsafe application path.");
                    return;
                }

                // Preserve a protected task from a different installed copy.
                if (string.Equals(target, trayPath, StringComparison.OrdinalIgnoreCase))
                {
                    action.Path = launcherPath;
                    action.Arguments = ElevatedLauncherCommand.GetArguments(
                        ElevatedLauncherCommand.TrayTarget, action.Arguments ?? string.Empty);
                    action.WorkingDirectory = directory;
                    task.RegisterChanges();
                    Logger.Instance.CreateInfoLog(nameof(AutoStartManager),
                        "The autorun task now starts the tray through the launcher.");
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Instance.CreateErrorLog(nameof(AutoStartManager), $"Cannot repair the autorun task: {ex.Message}");
        }
    }

    private static bool TryGetProtectedTaskTarget(string? actionPath, out string target)
    {
        target = string.Empty;
        if (string.IsNullOrWhiteSpace(actionPath))
            return false;

        string path = actionPath.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(path))
            return false;

        try
        {
            target = Path.GetFullPath(path);
            string directory = Path.GetDirectoryName(target)!;
            string tray = Path.Combine(directory, "CDPIUI_TrayIcon.exe");
            string launcher = ElevatedLauncherCommand.GetPath(directory);
            return (string.Equals(target, tray, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(target, launcher, StringComparison.OrdinalIgnoreCase)) &&
                PrivilegedPathTrust.IsProtectedApplicationDirectory(directory, tray, launcher);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string GetLauncherPath(string trayPath)
    {
        return ElevatedLauncherCommand.GetPath(Path.GetDirectoryName(trayPath) ?? string.Empty);
    }

    public static bool RemoveFromAutorun()
    {
        try
        {
            lock (SyncRoot)
            using (TaskService taskService = new TaskService())
            {
                taskService.RootFolder.DeleteTask(TaskName, false);
            }
            return true;
        }
        catch (Exception ex)
        {
            Logger.Instance.CreateErrorLog(nameof(AutoStartManager), $"Autorun error: {ex}");
        }
        return false;
    }
}
