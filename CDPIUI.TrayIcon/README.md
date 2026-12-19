**English** | [Русский](README.ru.md)

Project documentation: [index](../docs/README.md) · [engineering process](../docs/engineering.md).


# CDPIUI.TrayIcon

`CDPIUI.TrayIcon` is the background process of CDPI UI (`CDPIUI_TrayIcon.exe`).
It is a WinForms application for `net8.0-windows10.0.17763.0`, x64.
`app.manifest` sets `requireAdministrator`, so the tray always runs elevated.
The GUI runs as the desktop user and sends commands to the tray through a named pipe.
The pipe protocol is in [CDPIUI.Shared/Pipe/README.md](../CDPIUI.Shared/Pipe/README.md).

## Responsibilities

- Show the notification area icon and its menu.
- Start, stop and restart the components (Zapret, ByeDPI, GoodbyeDPI and others) through ConPTY.
- Stop the components when the tray process ends.
- Set and restore the system proxy.
- Add the tray to autorun and remove it.
- Run Conditional Launch tasks.
- Show toast notifications.
- Install MSI and EXE packages and application updates.
- Run GoodCheck and grant directory access for the GUI.
- Clean up before the MSI package uninstalls the application.

## Startup

`Program.cs` (`Programm.Main`) does these steps:

1. If the command line includes `--uninstall-cleanup`, the tray exits before normal startup. It first runs `UninstallHelper.Cleanup` only if SYSTEM supplied that argument alone.
2. It gets the mutex `Global\CDPIUI_TrayInstance`. It waits up to 10 seconds. If another tray has the mutex, it exits. An abandoned mutex is accepted.
3. At startup, `PackageStaging.CleanUp` removes unused protected stages under `.staging`. It keeps pending portable update seals and unresolved installer reservations. Active consumers hold their files open without delete sharing.
4. It restores a proxy backup that a previous tray left (`RegeditHelper.RestoreLeftoverSnapshot`).
5. It deletes the session file `.session\pipe.key` of an earlier start (`PipeSessionWriter`). Then it starts the pipe server. The pipe server makes a random pipe name, creates the pipe, and then writes the name and the new pipe key to `.session\pipe.key` (see [Pipe](../CDPIUI.Shared/Pipe/README.md#session-file)).
6. If a toast notification started the process, it creates `TrayApplicationContext`, handles the toast and does not do steps 7–11.
7. If the arguments request it, it starts the GUI as the desktop user (see the table below).
8. It renames `_Update.exe` to `Update.exe`, if `_Update.exe` exists.
9. It shows the notifications for update failure and for `--autorun`.
10. After 30 minutes, it asks the GUI to check for updates, if `NOTIFICATIONS/appUpdates` is `true`.
11. After 60 minutes, it asks the GUI to start the compatibility check, if `NOTIFICATIONS/compatibilityCheck` is `true`.
12. It creates `TrayApplicationContext`: the icon, the uninstall listener, the Conditional Launch engine and the notification handler.

If the pipe server cannot create the pipe or write the session file, it makes a new pipe name and tries again after 2 seconds. It never adds an instance to a pipe that another program created (`PipeOptions.FirstPipeInstance`).

In an MSI installation the Tray listens on a separate local v2 pipe named for its PID and start time.
It accepts only byte `1` from the system `msiexec.exe` within 2 seconds. It sends an idle close
request to the authenticated GUI. The request expires after 8 seconds. A refusal keeps the Tray
running. The regular menu command is separate. See [MSI upgrade](../NewSetup/README.md#upgrade-with-the-tray-running).

### Command-line arguments

| Argument | Effect |
|---|---|
| `--uninstall-cleanup` | Runs cleanup only for SYSTEM with no other arguments. In all other cases, the tray exits without cleanup. |
| `--autorun` | Asks the GUI for the startup strings of all autorun components (`GetAllStartupStrings`). It tries again each 5 seconds until the send succeeds. It shows the "minimized to tray" notification if `NOTIFICATIONS/trayHide` is `true`. |
| `--show-ui` | Starts the GUI. |
| `--gui-args:<data>` | With `--show-ui`: the arguments for the GUI. `GuiActivationArguments` decodes them. |
| `--gdpiui-migration=<data>` | Starts the GUI with this argument. |
| `--after-patching` | Starts the GUI. If `_Update.exe` cannot be renamed, it shows an update failure notification. |
| `--after-failed-update` | Starts the GUI and shows an update failure notification. |

The GUI starts the tray with `--autorun` or `--show-ui` when the GUI cannot connect to the pipe.
The autorun task starts the tray with `--autorun`.
Both start the tray through `CDPIUI_ElevatedLauncher.exe`. Refer to [Environment of an elevated start](#environment-of-an-elevated-start).

## Folders

| Folder | Content |
|---|---|
| `ConditionalLaunch/` | `ConditionalLaunchEngine` (triggers) and `ConditionalActionExecutor` (actions) |
| `Controls/` | Custom WinForms controls of the tray menu |
| `Forms/` | `EmptyForm` (hidden window that owns the icon), `TrayMenuForm` (the menu) |
| `Helper/` | `ProcessManager`, `TasksHelper`, `PipeHelper`, `MsiInstallerHelper`, `PackageStaging`, `TrustedPaths`, `ExecutableTrust`, `UninstallHelper`, `GoodCheckProcessHelper`, `StartupActionDispatcher`, `Utils` |
| `Helper/Basic/` | Pipe server, pipe access (`PipeAccessPolicy`), pipe session file (`PipeSessionWriter`), command handler, ConPTY, job object, run helper, registry, notifications, logger, error helper, taskbar |
| `Helper/Locale/` | `LocaleHelper`: tray strings in English and Russian, component names. The language is the language that the user selected in the app (`SYSTEM/language`). If this value is missing or unknown, the Windows display language is used |
| `Helper/Settings/` | `SettingsManager` (`XMLSettingsService`), `AutoStartManager` |
| `Assets/` | Icons (embedded resources) |

## Components and ConPTY

- `TasksHelper` is a `TasksManageService<ProcessManager>`. Each component id has one task.
- `GetProcessIdFullOutput` and `GetProcessIdState` apply to the task of the `componentId` in the message. If `componentId` is empty, they apply to all tasks. `GetAllProcessStates` applies to all tasks. `TasksHelper.SendTasksOutput` and `TasksHelper.SendTasksState` read a snapshot of the task list.
- `ProcessManager` keeps the executable and the arguments of the last start. A restart uses them again, unless the GUI sent `ProcessIdStartupArgsChanged`. In that case, the tray sends `GetStartupString` to the GUI.
- `ConPTYHelper` starts the process in a pseudo console with `CreateProcessW` and sends the output to the GUI.
- `ConPTYHelper` changes known output text to a `PrettyErrorCode`. A specific code has priority over `UNKNOWN`. A later `UNKNOWN` match does not replace a specific code.
- `ChildProcessJob` puts each component into one job object with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`. Windows stops the components when the tray process ends, also after a crash.
- GoodCheck runs in its own kill-on-close job (`GoodCheckProcessHelper`). The tray stops all components before it starts GoodCheck. The tray stops GoodCheck when the GUI disconnects.
- `StopService` stops the components that use WinDivert (`CSGIVS036`, `CSZTBN012`, `CSZTBN062`). Then it runs `sc stop WinDivert` and `sc delete WinDivert`.
- When the computer resumes, the tray waits up to 30 seconds for the network. Then it restarts the components that were running.
- On exit and on session end, the tray stops all components. It waits up to 5 seconds.

### Messages to a closed GUI

If the tray cannot send a message, `PipeHelper.TrySendMessage` starts `<tray directory>\CDPIUI.exe` as the desktop user with `--direct:<message>`.
This applies to all message targets. For background messages, the tray also adds `--create-no-window`.
See [CDPIUI.Shared/Pipe/README.md](../CDPIUI.Shared/Pipe/README.md#messages-when-the-gui-is-not-connected).

## Proxy

`ProxyMessageIds.Setup` sets the proxy for a component. `proxyType` can have two values:

- `ProxiFyre`: the tray starts ProxiFyre (from `Init`) in a second ConPTY.
- `AllSystem`: the tray writes `socks=<ip>:<port>` to the Internet settings of the desktop user.

The tray writes to `HKEY_USERS\<desktop user SID>` when the desktop user is not the tray user. Otherwise it writes to `HKEY_CURRENT_USER`.

Backup and restore:

1. Before the first change, the tray reads `ProxyEnable`, `ProxyServer` and `ProxyOverride`.
2. It writes this snapshot to `proxy-backup.json` in the tray directory.
3. When the component stops, the tray restores the snapshot and deletes the file.
4. If the tray did not restore the snapshot (crash, kill, shutdown), the next tray start restores it.

When one component starts a proxy, the tray stops the other components that use a proxy.

## Autorun

`AutoStartManager` creates the Task Scheduler task `CDPIUI_Autostart`:

- Trigger: logon of the current user.
- Action: `CDPIUI_ElevatedLauncher.exe tray --autorun` from the tray directory. The launcher starts the tray with `--autorun`. If the launcher does not exist, `AddToAutorun` fails.
- Run level: highest. Logon type: interactive token.
- No execution time limit. The task also runs on battery power.

Elevated startup requires a protected installation. Windows administration principals must own the executable paths and be the only principals with permission to modify them. A portable copy in a writable location such as Downloads cannot start the elevated tray. Use an MSI installation or have an administrator install the portable copy in a protected directory.

Start the protected copy to check the existing CDPIUI autorun task. The tray disables a recognized task with an unsafe target. If the task starts its tray directly, the tray changes the action to use the launcher. After moving a writable copy, open the protected copy and turn on Autostart in Settings. The previous task remains in effect until this migration takes place.

If `AddToAutorun` fails, the tray sends `Settings/AutorunFalse` to the GUI and shows a notification.

## Conditional Launch

`ConditionalLaunchEngine` reads the `.cdpitask` files from the tasks directory.
The default directory comes from the settings file path (`ConditionalTaskFileService.GetTasksDirectoryFromSettingsFile`).
The GUI can send a different directory in `ReloadTasks`. The tray accepts it only if `TrustedPaths.IsAllowed` accepts it.

- A `FileSystemWatcher` reloads the tasks when a file changes. After a watcher error, the engine creates a new watcher.
- Hot key triggers use `RegisterHotKey` on the `EmptyForm` window.
- Process triggers poll the process list each second.
- When more than one task matches, only the tasks with the highest priority run.
- Actions that need the GUI (`ApplyPreset`, `StartComponent`, `ToggleComponent`, `StartAutorunComponents`, `CheckStoreUpdates`, `CheckApplicationUpdates`) go to the GUI as `ExecuteAction`. The tray waits 45 seconds for the result.
- The tray does the other actions itself, or it opens a GUI window.

## Notifications

`NotifyHelper.ShowMessage` shows a toast notification with an `action` argument.
`HandleToastActionFromBackground` handles the action when the user clicks the toast:

| Action | Effect |
|---|---|
| `SHOW_MAIN_WINDOW` | Opens `MainWindow`. |
| `OPEN_PSEUDOCONSOLE(<id>)` | Opens `ViewWindow` for the component. |
| `OPEN_PROXY_SETUP` | Opens `ProxySetupUtilWindow`. |
| `OPEN_BEGIN_STORE_UPDATE_CHECK` | Opens the Store download page. |
| `UPDATE:OPEN_DOWNLOAD_PAGE` | Opens the update page of `MainWindow`. |
| `LOGGER:OPEN_TRAY_LOG`, `LOGGER:OPEN_MSI_LOG`, `UPDATE:OPEN_LOG` | Opens a log file. |

Component start and stop notifications show only if `NOTIFICATIONS/procState` is `true`.

## Packages and updates

### MSI and EXE packages

The tray processes one Store installer at a time. `MSIInstallation/Begin` queues the request in `MsiInstallerHelper`.

1. `TrustedPaths.IsAllowed` must accept the path. The file must be under `Store\Items\<store_id>` in an allowed application directory.
2. `StoreInstallerPublisherPolicy` selects the approved file and signer pairs by Store ID and extension. ProxiFyre (`ASPEWK002`) uses the Windows Packet Filter MSI and the Microsoft Visual C++ Redistributable EXE. Direct downloads and `install_msi` use the same check.
3. `PackageStaging.Stage` copies the file to `<tray directory>\.staging\<GUID>\`. It reads the selected file through an open handle and holds its parent directories during the copy. A link in the path stops staging. The tray holds the copy open for reading. Its SHA-256 must match an approved file. The SHA-256 of the signer certificate from the successful `WinVerifyTrust` check must match the same pair. The tray does not request a certificate revocation check.
4. The tray refuses launch if the policy is missing, Windows cannot verify the signature or either hash differs. Check the tray notification and installer log.
5. The tray creates `.installer-pending` before launch. It runs `msiexec.exe /i "<copy>" /passive /norestart` for `.msi` and `<copy> /install /passive /norestart` for `.exe`.
6. For an uninterrupted operation, exit codes 0 and 1638 give `Complete`. Exit codes 3010 and 1641 give `CompleteRestartRequest`. Other codes give `ExceptionHappens`.

`MSIInstallation/Kill` removes a queued request. A cancellation accepted during verification prevents launch. After launch, the tray requests termination and keeps the copy open while it waits for the process to exit.

If the launch call throws, the tray retains the marked copy and logs its path. Check whether installation started before you retry. If the wait fails, the tray waits up to 30 more seconds for the same process and reports the error. After confirmed exit it can remove the staging directory. If exit remains uncertain, it closes the handles and retains the marked directory. See the [Store guide](../CDPIUI.Core/Store/README.md#installers-in-the-tray) for recovery and publisher rotation.

### Application update

`Utils.StartUpdate` handles `Update/BeginApplicationUpdate`:

1. The path must be accepted by `TrustedPaths.IsAllowed`.
2. The tray copies the package to `.staging`. It holds the copy and its parent directories open from verification until the launch call returns. This prevents a write to the copy or a rename of its path during the check and handoff.
3. For an `.msi` package, the copy must have an Authenticode signature of a certificate from `Secret.TrustedCertificates` (`PackageStaging.HasPinnedSignature`). The release workflow signs `Setup.msi` with the catalog certificate. This certificate is self-signed. Thus the tray accepts a chain to an untrusted root, but it does not accept a changed file or another signer. Then the tray runs `msiexec.exe /i "<copy>" /qn+`, closes the GUI and exits.
4. For a ZIP package, the tray checks the limits of `ArchivePaths` (number of entries, total size, compression ratio) and rejects links. Then it extracts the package and verifies the `catalog.cat` of each layer with `CatalogVerifier` and `Secret.TrustedCertificates`. If any layer contains `update-manifest.json`, the tray checks all layers against the signed plan for the installed `CDPIUI.exe` version. The tray checks the file permissions and holds the file open while it reads that version. An invalid manifest or mixed formats stop the update. Only after these checks does the tray seal the open archive for one use. Then it runs `Update.exe --directory-to-zip "<copy>" --destination-directory "<tray directory>"`.

Before an application MSI launch, the tray reserves the staging directory with `.installer-pending`. It records the returned MSI client process ID there. At startup, the tray keeps the directory while this ID is in use. Reuse of the ID can delay cleanup. A missing client record in the marker, an incomplete record or a process lookup error keeps the reservation in place.

If verification fails or the launcher returns no process, the tray closes the handles and removes the unused copy. If it cannot hold the path or determine whether the process started, it leaves the copy in place. Check the update log and make sure the installer or updater has exited before removing any retained files. The tray does not wait for the update to finish.

## Elevated start of a program

The tray starts components (`ConPTYHelper`), the `--help` capture and GoodCheck with administrator rights. The GUI sends the path and the arguments. Before each start, the tray does these checks:

1. The path must be accepted by `TrustedPaths.IsAllowed`.
2. In an MSI installation, for a program outside the installation folder, `ExecutableTrust.AcquireAsync` opens the program and every code file (`.exe`, `.dll`, `.sys`, `.lua`, `.bat`, `.cmd`, `.ps1`, `.vbs`, `.js`, `.com`) of its Store item folder for reading, subfolders included. A program that is not in a Store item gives its own folder. While these handles are open, no process can change, rename or delete these files. A link (symbolic link or junction) in that folder rejects the start, because the lock would not hold the file it points to.
3. The arguments are checked with the files they refer to locked by the same lease (`FileWritingOptions`):
   - An option that writes a file (`--debug=@<file>`, `--wf-save`, `--hostlist-auto`, `--hostlist-auto-debug`) must point into the application directories. The option name is read the way the component reads it: without quotes, split like the MSVC runtime and like Cygwin (winws), and with the unique prefixes that `getopt_long` accepts (`--debu=` is `--debug=`).
   - The tray reads the argument files (`@<file>`) through locked handles, to a maximum of 4 levels. A missing file, or a file nested deeper, rejects the start.
   - The tray holds the folders from the application directory down to each file that an option writes (`ExecutableLease.GuardWriteTarget`). While the component runs, they cannot be renamed, deleted or turned into a link. An existing file must not be a link or have a second name (hard link).
   - The tray rejects alternate data streams. It keeps an existing output file open until the writer exits. A writer can overwrite or append text if it permits shared reading. Exclusive access and replacement by rename can fail. The check leaves a missing file absent and holds only its parent folders.
   - Zapret2 runs the Lua code of `--lua-init`: inline, or from `@<file>`. A file of the locked component folder is part of the program fingerprint. Other code (inline, or a file elsewhere, locked like an argument file) must be approved: the tray asks once for each new code and keeps its hash.
4. In an MSI installation the program must have one of these:
   - The same fingerprint as at an earlier approved start. The fingerprint is the SHA-256 of the paths (relative to the item folder) and the contents of the locked code files.
   - A Store item catalog (`<item>\catalog.cat`) that has the signature of a pinned certificate and agrees with the code files. Data files (lists and other files) are not compared, because the user can change them.
   - The approval of the user. The tray shows a question with the path, the SHA-256 and the signer. The signer is shown only when `WinVerifyTrust` accepts the signature. Programs of the user cannot click its buttons, because Windows blocks input from a lower integrity level. A question that is not answered in 2 minutes counts as No, so a start does not hold the component and pipe locks forever.
5. The tray saves the approved fingerprints in `<installation folder>\.trust\approved.txt`, one line per entry: the fingerprint, a tab and the path of the program or the folder, or `code:` and the hash of approved Lua code. Only administrators can change this folder.
6. The tray keeps the handles until the process has exited. On a stop it ends the process and waits for it before it releases them. The process loads its DLLs after it starts and can load more later, so the files must stay locked for the whole run. An update of the item stops the component first, so the handles do not block it.

The tray reserves application utility names and files in the installation root. This rule also applies to an independent component named `Update.exe`.
Before approval, the tray compares the selected program's Windows volume and file ID with `Update.exe` and `_Update.exe` in the installation.
A second name for either file cannot start a component. The tray reads the selected file through its lease or directly in a protected folder.
If it cannot identify the selected program, it refuses the request. The same checks apply to configured GoodCheck children.
Use the [verified update workflow](../Update/README.md) for application maintenance.

GoodCheck starts the components itself: the program from the `ZapretFolder`, `GoodbyeDPIFolder` and `ByeDPIFolder` folders of its `config.ini`, with each line of the strategy list (`-s`) as the arguments. In each supported installation layout, `ExecutableTrust.AcquireGoodCheckChildrenAsync` holds `config.ini` and the strategy list open. It requires fully qualified child folder paths and applies the component role check to each configured program before accepting its folder. It checks each strategy like the arguments of a component, without a folder for relative paths.

`ExecutableLease` (the locks, the fingerprint and the write targets) and `ExecutableApprovals` (the approval file and the Store item folder) are in `CDPIUI.Shared/Security`, so `CDPIUI.Tests` can test them. `ExecutableTrust` in the tray decides and asks the user.

A protected portable installation uses the same component fingerprint, argument checks, and file leases as an MSI installation. A folder inside the installation gets the trusted-code exemption only if it meets the protected-path policy.

A limit that the tray cannot close: a process started by the component (`ChildProcessJob` keeps it) can run after the component exits and its files are released.

CAUTION: Do not start a program with administrator rights without `ExecutableTrust.AcquireAsync`.

## Environment of an elevated start

UAC makes the environment of an elevated process from the user profile. Thus the user variables (`HKCU\Environment`) apply to the process, and each process of the user can change these variables. The .NET host and CoreCLR read some of them:

- `DOTNET_ROOT`, `DOTNET_ROOT(x86)` and `DOTNET_ROOT_X64` select the .NET runtime of a framework-dependent program.
- `CORECLR_ENABLE_PROFILING` with `CORECLR_PROFILER_PATH` (and the `COR_*` names) loads a profiler DLL.
- `DOTNET_STARTUP_HOOKS`, `DOTNET_ADDITIONAL_DEPS` and `DOTNET_SHARED_STORE` load more assemblies.
- `COREHOST_TRACE`, `COREHOST_TRACEFILE` and the `DOTNET_*` and `COMPlus_*` runtime settings write traces and dumps or open diagnostic ports.

The tray and `EditHostFile.exe` are framework-dependent .NET programs. With these variables, they would run code of the user with administrator rights. Thus no caller starts them elevated directly. The callers start `CDPIUI_ElevatedLauncher.exe` from the application directory. Refer to [CDPIUI.ElevatedLauncher/README.md](../CDPIUI.ElevatedLauncher/README.md).

| Caller | Command |
|---|---|
| GUI, when it cannot connect to the pipe (`PipeClientService`) | `CDPIUI_ElevatedLauncher.exe tray --autorun` or `tray --show-ui [...]`, verb `runas` |
| Autorun task `CDPIUI_Autostart` | `CDPIUI_ElevatedLauncher.exe tray --autorun` |
| Hosts file editor (`HostsFileEditService`) | `CDPIUI_ElevatedLauncher.exe hosts /add` (or `/remove`, `/recover`), verb `runas` |

The launcher is a Native AOT program. It has no .NET host and no CLR, so these variables do not act on it. It removes each variable whose name starts with `DOTNET_`, `COREHOST_`, `CORECLR_`, `COR_` or `COMPlus_`. Then it starts the program from its own directory with the same arguments.

The processes that the tray starts get the environment of the tray. This environment has no runtime variables. This applies to the components, GoodCheck, `msiexec.exe` and `Update.exe`. `Update.exe` gives the same environment to the tray that it starts after an update.

The MSI uninstaller runs `CDPIUI_TrayIcon.exe --uninstall-cleanup` as SYSTEM, and the cleanup runs `EditHostFile.exe /remove`. The SYSTEM profile is not the user profile, so the user variables do not apply.

CAUTION: Do not start the tray or `EditHostFile.exe` directly with the `runas` verb or from a task. Start them through `CDPIUI_ElevatedLauncher.exe`.

## Uninstall cleanup

The MSI uninstaller runs `CDPIUI_TrayIcon.exe --uninstall-cleanup` as SYSTEM. `UninstallHelper.Cleanup` does these steps:

1. It sets the event `Global\CDPIUI_TrayShutdown`. Each running tray exits as if the user clicked Exit, so it stops the components and restores the proxy.
2. It waits up to 20 seconds for the trays to exit.
3. It stops the processes that `ApplicationPathMatcher` finds in the installation directory or in `\AppData\Local\CDPIUI\`.
4. It stops and deletes the `WinDivert*` services whose `ImagePath` belongs to the application.
5. It deletes the `CDPIUI_Autostart` task.
6. It runs `EditHostFile.exe /remove`.
7. It deletes `Logs`, `.update-staging`, `.update-backup`, `.old`, `.staging`, `.trust`, `.session`, `update.log` and `.update-manifest` in the installation directory.

The cleanup does not read the settings and does not write logs, because the SYSTEM profile is not the user profile.

## Settings and logs

- `SettingsManager` uses the first `Settings.xml` that exists:
  1. `<tray directory>\Settings\Settings.xml`
  2. `%LOCALAPPDATA%\CDPIUI\Settings\Settings.xml` of the desktop user
  3. `%LOCALAPPDATA%\CDPIUI\Settings\Settings.xml` of the tray user
- If no file exists, the tray selects the path of a new file:
  - For an MSI installation, the tray uses `%LOCALAPPDATA%\CDPIUI\Settings\Settings.xml` of the desktop user. The GUI of an MSI installation uses the same file.
  - In all other conditions, the tray uses item 1.
- The tray finds an MSI installation with the registry value `HKLM\Software\Storik4\CDPI UI\InstallLocation` (`Utils.IsInstalledByMsi`). The value must be equal to the tray directory. The GUI uses the same check (`CDPIUI.Core/State.cs`).
- The GUI sends `Settings/ReloadSettings` after it changes a setting that the tray reads.
- The tray writes logs to `<tray directory>\Logs\`. `DEBUG` builds write all levels. Release builds use `DEBUG/logLevel` (default `WARN`).

## Development

You must start the tray elevated and the GUI as a normal user. Some GUI features do not work when the GUI is elevated.

1. Create `CDPIUI.Shared/Secrets/Secret.cs` (see [CDPIUI.Shared/README.md](../CDPIUI.Shared/README.md#secrets)).
2. Start `CDPIUI.TrayIcon` as administrator. In Visual Studio, start Visual Studio as administrator.
3. Start `CDPIUI` as the normal desktop user.

Notes:

- In `DEBUG` builds, the pipe peer check compares only file names. Thus the GUI and the tray can run from different output directories.
- The tray starts only executables below its own directory or below `%LOCALAPPDATA%\CDPIUI` (`TrustedPaths`). To test components, run the GUI and the tray from the same directory. You can use the publish directory of `.github/scripts/build_portable.ps1`.
- The tray starts the GUI from `<tray directory>\CDPIUI.exe`. With different output directories, the tray cannot start the GUI.
- The GUI and the autorun task start the tray through `CDPIUI_ElevatedLauncher.exe` in the same directory. `AddToAutorun` fails if the launcher is not there. A Debug build of the launcher (`dotnet build`) also starts the programs, but it is not Native AOT, so the .NET variables act on it.
- Two trays cannot run at the same time. Close the installed tray before you start a development build.

## Security rules

The tray is elevated, and the GUI is not. Treat each pipe message as data from a less trusted process.

- Accept pipe clients only after the peer check and the pipe key authorization (see the pipe README). The tray makes a new pipe name and a new key at each start. It writes them to the session file only after it has created the pipe. An empty key authorizes no client. A failed authorization disconnects the client.
- Check each path from the GUI with `TrustedPaths` before you run or install it:
  - `IsAllowed`: below the tray directory, `%LOCALAPPDATA%\CDPIUI` of the tray user, or `%LOCALAPPDATA%\CDPIUI` of the desktop user.
  - `TrustedPathValidator` rejects a path that has a symbolic link or a junction below the root.
- Accept only a named `StoreAccessTargetIds` value in `GrantAccessRequest`. Resolve its application or desktop-profile root in the tray. Reject either root if its resolved path overlaps the registered MSI directory. Open every Store path component through retained no-follow handles. Open the final directory exclusively and grant inheritable Modify and Synchronize access through that handle. Existing child ACLs stay intact. New files and folders inherit the granted access.
- Copy a package to `.staging` before you check it. Check and run the copy, not the original file.
- Require the approved file and signer pair for each Store installer. Keep the pinned Authenticode certificate check for `Setup.msi` and pinned catalog checks for application patches.
- Start a program only through `ExecutableTrust.AcquireAsync`, and check its arguments with `FileWritingOptions` (see [Elevated start of a program](#elevated-start-of-a-program)).
- Limit an archive with `ArchivePaths` before you extract it.
- Use full paths for system tools (`msiexec.exe`, `sc.exe`, `powershell.exe`, `explorer.exe`, `notepad.exe`).
- Start processes with `UseShellExecute = false` (`RunHelper.Run`).
- Do not use `ShellExecute` from the tray to open a file or a URL. File associations come from the user, so the handler can run elevated. Use `RunHelper.RunAsDesktopUser`, as `NotifyHelper.OpenFileInDefaultApp` does with `explorer.exe`.
- Start the GUI with `RunHelper.RunAsDesktopUser`. It uses the token of the shell process, so the GUI does not run elevated.
- Start the tray and `EditHostFile.exe` elevated only through `CDPIUI_ElevatedLauncher.exe` (see [Environment of an elevated start](#environment-of-an-elevated-start)).
- `GrantAccess` gives `Modify` access only to the tray user.

WARNING: Do not add a pipe handler that runs a file or changes access without a `TrustedPaths` check.
