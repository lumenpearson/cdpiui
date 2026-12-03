using System.Diagnostics;
using System.Globalization;
using System.Windows.Forms;
using CDPIUI.Shared.ConditionalLaunch;
using CDPIUI.TrayIcon.Helper;
using CDPIUI.TrayIcon.Helper.Basic;

namespace CDPIUI.TrayIcon.ConditionalLaunch;

internal sealed class ConditionalLaunchEngine : IDisposable
{
    private static readonly Lazy<ConditionalLaunchEngine> LazyInstance =
        new(() => new ConditionalLaunchEngine());

    private readonly object _sync = new();
    private readonly ConditionalHotKeyRegistry _hotKeys = new();
    private readonly ProcessTriggerStates _processStates = new();
    private readonly ConditionalServiceApprovalStore _approvalStore = new();
    private readonly ConditionalTaskRunner _runner;

    private List<ConditionalTask> _tasks = [];
    private List<ConditionalTask> _loadedTasks = [];
    private Control? _messageWindow;
    private IntPtr _windowHandle;
    private string? _tasksDirectory;
    private ConditionalTaskFolderWatcher? _watcher;
    private System.Threading.Timer? _processTimer;
    private System.Threading.Timer? _reloadTimer;
    private int _isPolling;
    private long _approvalGeneration;
    private bool _approvalSnapshotReady;
    private bool _approvalSnapshotNeedsDesktopUser;
    // Without process triggers the process list is not read at all.
    private volatile bool _hasProcessTriggers;
    private bool _disposed;

    public static ConditionalLaunchEngine Instance => LazyInstance.Value;

    private ConditionalLaunchEngine()
    {
        _runner = new ConditionalTaskRunner(_sync, new ConditionalServiceConsent(
            GetDesktopUser, IsCurrentForServiceApproval, _approvalStore.Contains, SaveServiceApproval,
            task => Task.Run(() => ExecutableTrust.AskForConsent(
                LocaleHelper.GetLocaleString("ConditionalLaunchNotificationTitle"),
                string.Format(LocaleHelper.GetLocaleString("ConditionalServiceApprovalQuestion"),
                    string.Concat(task.Name.Where(character => !char.IsControl(character) &&
                        char.GetUnicodeCategory(character) != UnicodeCategory.Format).Take(128))))),
            canStop => TasksHelper.Instance.StopConditionalNetworkService(canStop)));
    }

    public void Start(Control messageWindow)
    {
        ArgumentNullException.ThrowIfNull(messageWindow);
        var windowHandle = messageWindow.Handle;
        if (windowHandle == IntPtr.Zero)
            throw new ArgumentException("A valid window handle is required.", nameof(messageWindow));

        lock (_sync)
        {
            if (_windowHandle != IntPtr.Zero)
                return;

            _messageWindow = messageWindow;
            ConfigureTasksDirectory(
                ConditionalTaskFileService.GetTasksDirectoryFromSettingsFile(
                    SettingsManager.Instance.SettingsFilePath));

            Logger.Instance.CreateDebugLog(
                nameof(ConditionalLaunchEngine),
                $"Starting conditional launch engine. Tasks directory: '{_tasksDirectory}'.");

            _processTimer = new System.Threading.Timer(
                _ => PollProcesses(),
                null,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
            _windowHandle = windowHandle;
        }

        Reload();
        _processTimer?.Change(TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    public void Reload(string? tasksDirectory = null)
    {
        var messageWindow = _messageWindow;
        if (messageWindow != null && messageWindow.InvokeRequired)
        {
            try
            {
                messageWindow.BeginInvoke(new Action(() => Reload(tasksDirectory)));
            }
            catch (InvalidOperationException)
            {
                // The window is closing, so the engine stops and needs no reload.
            }
            return;
        }

        string? directory;
        long generation;
        lock (_sync)
        {
            if (_disposed)
                return;

            _approvalSnapshotReady = false;
            _approvalSnapshotNeedsDesktopUser = false;
            generation = ++_approvalGeneration;

            // The GUI may have replaced the folder at the same path since the watcher opened it.
            if (!string.IsNullOrWhiteSpace(tasksDirectory) &&
                TrustedPaths.IsAllowed(tasksDirectory, "conditional tasks directory"))
            {
                ConfigureTasksDirectory(tasksDirectory, recreateWatcher: true);
            }
            else if (_tasksDirectory is { } selectedDirectory)
            {
                if (!TrustedPaths.IsAllowed(selectedDirectory, "conditional tasks directory"))
                    return;
                ConfigureTasksDirectory(selectedDirectory);
            }
            directory = _tasksDirectory;
        }

        if (string.IsNullOrWhiteSpace(directory))
            return;

        int skippedFiles = 0;
        ConditionalTaskSnapshotReload.Reload(
            () => ConditionalTaskFileService.LoadExecutionSnapshot(directory, (path, error) =>
            {
                skippedFiles++;
                Logger.Instance.CreateWarningLog(
                    nameof(ConditionalLaunchEngine),
                    $"Skipped conditional task file \"{path}\": {error.Message}");
            }),
            loadedTasks =>
            {
                lock (_sync)
                {
                    if (!_disposed && _approvalGeneration == generation)
                    {
                        ApplyLoadedTasks(loadedTasks, skippedFiles);
                        string? desktopUser = GetDesktopUser();
                        _approvalSnapshotNeedsDesktopUser = desktopUser == null;
                        _approvalSnapshotReady = desktopUser != null && _approvalStore.Reconcile(desktopUser, loadedTasks);
                    }
                }
            },
            error => Logger.Instance.CreateErrorLog(
                nameof(ConditionalLaunchEngine),
                $"Cannot load conditional tasks: {error}"));
    }

    // The caller holds _sync.
    private void ApplyLoadedTasks(IReadOnlyList<ConditionalTask> loadedTasks, int skippedFiles)
    {
        UnregisterHotKeys();

        // Any write to the folder reloads all tasks: only the states of tasks that were
        // removed or changed are reset, so a pending delayed action of another task stays.
        var oldSignatures = _loadedTasks.ToDictionary(task => task.Id, GetSignature, StringComparer.OrdinalIgnoreCase);
        var unchangedIds = loadedTasks
            .Where(task => oldSignatures.TryGetValue(task.Id, out var signature) && signature == GetSignature(task))
            .Select(task => task.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _processStates.ResetExcept(unchangedIds);
        _runner.ResetApprovalNotices(unchangedIds);

        _loadedTasks = loadedTasks.ToList();
        _tasks = _loadedTasks.Where(task => task.IsEnabled).ToList();
        _hasProcessTriggers = EnumerateProcessTriggers().Any(binding =>
            !string.IsNullOrWhiteSpace(binding.Trigger.GetParameter("processName")));
        RegisterHotKeys();

        int fileCount = loadedTasks.Count + skippedFiles;
        Logger.Instance.CreateDebugLog(
            nameof(ConditionalLaunchEngine),
            $"Conditional tasks reloaded: {loadedTasks.Count} valid, {_tasks.Count} enabled, {fileCount} files total.");
        if (skippedFiles != 0)
        {
            Logger.Instance.CreateWarningLog(
                nameof(ConditionalLaunchEngine),
                $"Ignored {skippedFiles} invalid conditional task file(s).");
        }
    }

    public bool HandleWindowMessage(ref Message message)
    {
        if (message.Msg != ConditionalHotKeyRegistry.WmHotKey)
            return false;

        List<ConditionalTask>? tasks;
        lock (_sync)
            tasks = _hotKeys.GetTasks(message.WParam.ToInt32());

        if (tasks == null || tasks.Count == 0)
            return false;

        Logger.Instance.CreateDebugLog(
            nameof(ConditionalLaunchEngine),
            $"Hot key received for {tasks.Count} conditional task(s).");
        _runner.RunHighestPriority(tasks);
        return true;
    }

    public bool RunTask(string? taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return false;

        ConditionalTask? task;
        lock (_sync)
        {
            task = _loadedTasks.FirstOrDefault(item => string.Equals(
                item.Id,
                taskId,
                StringComparison.OrdinalIgnoreCase));
        }

        if (task == null)
        {
            Logger.Instance.CreateWarningLog(
                nameof(ConditionalLaunchEngine),
                $"Cannot run conditional task '{taskId}': task was not found.");
            return false;
        }

        Logger.Instance.CreateDebugLog(
            nameof(ConditionalLaunchEngine),
            $"Manual run requested for conditional task '{task.Name}' ({task.Id}).");
        _ = _runner.RunOnceAsync(task, manual: true);
        return true;
    }

    // The caller holds _sync.
    private void RegisterHotKeys() => _hotKeys.Register(_windowHandle, _tasks);

    // The caller holds _sync.
    private void UnregisterHotKeys() => _hotKeys.UnregisterAll(_windowHandle);

    private void PollProcesses()
    {
        if (!_hasProcessTriggers)
            return;

        if (Interlocked.Exchange(ref _isPolling, 1) != 0)
            return;

        try
        {
            var runningProcessNames = GetRunningProcessNames();

            List<TriggerBinding> newlyMatched;
            lock (_sync)
                newlyMatched = _processStates.Update(EnumerateProcessTriggers(), runningProcessNames);

            ScheduleHighestPriority(newlyMatched);
        }
        catch (Exception ex)
        {
            Logger.Instance.CreateErrorLog(
                nameof(ConditionalLaunchEngine),
                $"Process condition polling failed: {ex}");
        }
        finally
        {
            Interlocked.Exchange(ref _isPolling, 0);
        }
    }

    private static HashSet<string> GetRunningProcessNames()
    {
        HashSet<string> runningProcessNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                runningProcessNames.Add(process.ProcessName);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                // The process exited after the list was taken; it is not running.
            }
            finally
            {
                process.Dispose();
            }
        }
        return runningProcessNames;
    }

    private void ScheduleHighestPriority(IReadOnlyCollection<TriggerBinding> matches)
    {
        if (matches.Count == 0)
            return;

        var taskMatches = matches
            .GroupBy(match => match.Task.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderBy(match => match.Trigger.DelaySeconds).First())
            .ToList();
        var highestPriority = taskMatches.Max(match => (int)match.Task.Priority);
        Logger.Instance.CreateDebugLog(
            nameof(ConditionalLaunchEngine),
            $"Process condition matched {taskMatches.Count} task(s); scheduling priority {highestPriority}.");
        foreach (var match in taskMatches.Where(match => (int)match.Task.Priority == highestPriority))
        {
            CancellationTokenSource? cancellation;
            lock (_sync)
                cancellation = _processStates.BeginPending(match.StateKey);
            if (cancellation == null)
                continue;

            _ = RunAfterDelayAsync(match, cancellation);
        }
    }

    private async Task RunAfterDelayAsync(
        TriggerBinding match,
        CancellationTokenSource cancellation)
    {
        try
        {
            if (match.Trigger.DelaySeconds > 0)
                await Task.Delay(TimeSpan.FromSeconds(match.Trigger.DelaySeconds), cancellation.Token);

            if (!cancellation.IsCancellationRequested)
                await _runner.RunOnceAsync(match.Task);
        }
        catch (OperationCanceledException)
        {
            // The trigger was cancelled during the delay; the task must not run.
        }
        finally
        {
            lock (_sync)
                _processStates.EndPending(match.StateKey, cancellation);
            cancellation.Dispose();
        }
    }

    private void ConfigureTasksDirectory(string directory, bool recreateWatcher = false)
    {
        directory = Path.GetFullPath(directory);
        _tasksDirectory = directory;
        if (ConditionalTaskFolderWatcher.Rebind(ref _watcher, directory, TaskFilesChanged, TaskWatcherError, recreateWatcher))
        {
            Logger.Instance.CreateDebugLog(
                nameof(ConditionalLaunchEngine),
                $"Using conditional tasks directory: '{directory}'.");
        }
    }

    // After a buffer overflow the watcher stops raising events for good: it is created
    // again and the tasks are reloaded, so later changes are not missed.
    private void TaskWatcherError(object sender, ErrorEventArgs e)
    {
        Logger.Instance.CreateWarningLog(nameof(ConditionalLaunchEngine), $"Task folder watcher failed: {e.GetException()?.Message}");
        lock (_sync)
        {
            if (_disposed)
                return;

            TaskFilesChanged(sender, new FileSystemEventArgs(WatcherChangeTypes.Changed, _tasksDirectory ?? string.Empty, null));
            if (_tasksDirectory is { } directory && TrustedPaths.IsAllowed(directory, "conditional tasks directory"))
            {
                try
                { ConfigureTasksDirectory(directory, recreateWatcher: true); }
                catch (Exception ex) { Logger.Instance.CreateErrorLog(nameof(ConditionalLaunchEngine), $"Cannot watch the task folder: {ex.Message}"); }
            }
        }
    }

    private static string GetSignature(ConditionalTask task) =>
        System.Text.Json.JsonSerializer.Serialize(task);

    private static string? GetDesktopUser() => PipeAccessPolicy.GetDesktopUserSid()?.Value;

    private bool SaveServiceApproval(ConditionalTask task, ConditionalServiceApproval approval)
    {
        lock (_sync)
        {
            return approval == ConditionalServiceConsent.CreateApproval(GetDesktopUser(), task) &&
                IsCurrentForServiceApproval(task) && _approvalStore.Save(approval);
        }
    }

    private bool IsCurrentForServiceApproval(ConditionalTask task)
    {
        string? fingerprint = ConditionalServiceConsent.Fingerprint(task);
        if (fingerprint == null || !Guid.TryParse(task.Id, out Guid taskId))
            return false;

        long generation;
        lock (_sync)
        {
            if (_disposed || (!_approvalSnapshotReady && !_approvalSnapshotNeedsDesktopUser))
                return false;

            ConditionalTask[] matches = _loadedTasks.Where(item =>
                Guid.TryParse(item.Id, out Guid candidate) && candidate == taskId).ToArray();
            if (matches.Length != 1 || ConditionalServiceConsent.Fingerprint(matches[0]) != fingerprint)
                return false;

            // The desktop owner can be unavailable while the shell starts. A successfully published,
            // unchanged snapshot can reconcile once after the owner becomes available.
            if (_approvalSnapshotNeedsDesktopUser && GetDesktopUser() is string desktopUser)
            {
                _approvalSnapshotNeedsDesktopUser = false;
                _approvalSnapshotReady = _approvalStore.Reconcile(desktopUser, _loadedTasks);
            }
            if (!_approvalSnapshotReady)
                return false;
            generation = _approvalGeneration;
        }

        try
        {
            // A watcher delivery can lag behind an edit. Recheck the file with the shared per-file byte and XML limits.
            ConditionalTask selected = ConditionalTaskFileService.Load(task.FilePath!);
            if (!Guid.TryParse(selected.Id, out Guid selectedId) || selectedId != taskId ||
                ConditionalServiceConsent.Fingerprint(selected) != fingerprint)
                return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidDataException or InvalidOperationException or System.Xml.XmlException)
        {
            return false;
        }

        lock (_sync)
            return !_disposed && _approvalSnapshotReady && _approvalGeneration == generation;
    }

    private void TaskFilesChanged(object sender, FileSystemEventArgs e)
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            _approvalSnapshotReady = false;
            _approvalSnapshotNeedsDesktopUser = false;
            _approvalGeneration++;

            _reloadTimer?.Dispose();
            _reloadTimer = new System.Threading.Timer(
                _ => Reload(),
                null,
                TimeSpan.FromMilliseconds(500),
                Timeout.InfiniteTimeSpan);
        }
    }

    private static bool IsProcessTrigger(ConditionalTriggerType type)
    {
        return type != ConditionalTriggerType.HotKey;
    }

    private IEnumerable<TriggerBinding> EnumerateProcessTriggers()
    {
        foreach (var task in _tasks)
        {
            for (var index = 0; index < task.Triggers.Count; index++)
            {
                var trigger = task.Triggers[index];
                if (IsProcessTrigger(trigger.Type))
                    yield return new TriggerBinding(task, trigger, $"{task.Id}|{index}");
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;

            UnregisterHotKeys();
            _processStates.Clear();
            _loadedTasks.Clear();
            _tasks.Clear();
            _hasProcessTriggers = false;

            _watcher?.Dispose();

            _processTimer?.Dispose();
            _reloadTimer?.Dispose();
            _messageWindow = null;
        }
    }
}
