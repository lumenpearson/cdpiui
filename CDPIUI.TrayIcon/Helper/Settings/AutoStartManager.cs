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
    internal enum RepairAction
    {
        Preserve,
        Disable,
        Migrate,
    }

    internal const string TaskName = "CDPIUI_Autostart";

    private const string TaskAuthor = "CDPI UI Tray Icon";
    private const string TrayFileName = "CDPIUI_TrayIcon.exe";
    private const string AutorunArgument = "--autorun";
    private static readonly string LauncherArguments =
        ElevatedLauncherCommand.GetArguments(ElevatedLauncherCommand.TrayTarget, AutorunArgument);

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
                taskDefinition.RegistrationInfo.Author = TaskAuthor;

                LogonTrigger trigger = new LogonTrigger
                {
                    UserId = System.Security.Principal.WindowsIdentity.GetCurrent().Name,
                };
                taskDefinition.Triggers.Add(trigger);

                taskDefinition.Actions.Add(new ExecAction(launcherPath, LauncherArguments, applicationDirectory));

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

                TaskDefinition definition = task.Definition;
                ActionCollection actions = definition.Actions;
                if (actions.Count != 1 || actions[0] is not ExecAction action)
                    return;

                RepairAction repair = GetRepairAction(definition.RegistrationInfo.Author,
                    action.Path, action.Arguments, trayPath,
                    static path => PrivilegedPathTrust.IsProtectedApplicationDirectory(Path.GetDirectoryName(path), path));
                if (repair == RepairAction.Disable)
                {
                    task.Enabled = false;
                    Logger.Instance.CreateWarningLog(nameof(AutoStartManager),
                        "Disabled an existing autorun task with an unsafe application path.");
                    return;
                }

                if (repair == RepairAction.Migrate)
                {
                    action.Path = launcherPath;
                    action.Arguments = LauncherArguments;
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

    internal static RepairAction GetRepairAction(string? author, string? actionPath, string? arguments,
        string currentTray, Func<string, bool> isProtected)
    {
        if (!string.Equals(author, TaskAuthor, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(actionPath))
            return RepairAction.Preserve;

        string path = actionPath.Trim().Trim('"');
        string fileName = Path.GetFileName(path);
        string? command = arguments?.Trim();
        bool isDirectTray = string.Equals(fileName, TrayFileName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(command, AutorunArgument, StringComparison.Ordinal);
        bool isLauncher = string.Equals(fileName, ElevatedLauncherCommand.FileName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(command, LauncherArguments, StringComparison.Ordinal);
        if (!isDirectTray && !isLauncher)
            return RepairAction.Preserve;

        try
        {
            if (!Path.IsPathFullyQualified(path))
                return RepairAction.Disable;

            string target = Path.GetFullPath(path);
            if (!isProtected(target) ||
                (isLauncher && !isProtected(Path.Combine(Path.GetDirectoryName(target)!, TrayFileName))))
            {
                return RepairAction.Disable;
            }

            return isDirectTray && string.Equals(target, currentTray, StringComparison.OrdinalIgnoreCase)
                ? RepairAction.Migrate : RepairAction.Preserve;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return RepairAction.Disable;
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
