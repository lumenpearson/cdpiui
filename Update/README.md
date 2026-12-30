**English** | [Русский](README.ru.md)

Project documentation: [index](../docs/README.md) · [engineering process](../docs/engineering.md).


# Update

`Update.exe` is a .NET 8 WinForms tool. It installs an application patch
(`.cdpipatch`) into the installation folder. Then it starts the tray again.

`Update.exe` is a framework-dependent single file, as the tray is. It uses the .NET 8 Desktop
Runtime that the tray also uses. The tool replaces the application files while it operates.
Thus it must not load a DLL from the installation folder. The single file contains all the code
of the tool. Refer to [Build](#build).

`Update.exe` cannot replace itself while it runs. Thus a patch contains a new updater as
`_Update.exe`. At the next start, the tray changes the name of `_Update.exe` to `Update.exe`
(`CDPIUI.TrayIcon/Program.cs`, `.github/scripts/make_patch.ps1`).

## Start

Only the elevated tray starts `Update.exe`. The sequence is as follows:

1. The GUI sends the `BeginApplicationUpdate` message with the path of the prepared patch
   (`CDPIUI.Core/Features/ApplicationUpdate.cs`).
2. The tray receives the message (`CDPIUI.TrayIcon/Helper/Basic/CommandsHandler.cs`) and calls
   `Utils.StartUpdate` (`CDPIUI.TrayIcon/Helper/Utils.cs`).
3. The tray checks that the signed-in desktop user cannot change the installation path or the
   staging root. It copies the package to a new administrator-only `<install>\.staging\<GUID>\`
   directory. The elevated ZIP update stops if the installation is writable by the desktop user.
4. The tray holds the staged package open for reading while it verifies the signed catalogs and
   records the archive's SHA-256 in a one-use seal beside the package
   (`CDPIUI.TrayIcon/Helper/PackageStaging.cs`).
5. The tray starts `Update.exe` with this command line:

```
Update.exe --directory-to-zip "<staged .cdpipatch>" --destination-directory "<install folder>"
```

The [CI and release documentation](../.github/RELEASES.md#how-the-application-applies-a-patch)
gives the full check procedure.

Notes on the arguments (`Update/Program.cs`):

- `--directory-to-zip` is the path of the ZIP package, not of a directory.
- The tool removes the `"` characters at the start and at the end of each value. A quoted path that ends with `\` gives a trailing `"`.
- The package must be the tray's existing `<install>\.staging\<GUID>\<file>` copy. The tool
  rejects links in that path, so caller-selected bytes outside protected staging are not an
  update capability.
- The updater independently checks that the installation, staged archive, and seal are protected.
  It consumes the seal and verifies its hash before the window opens. It extracts the archive
  through the same read handle it used to verify the hash.
- The running file must be `Update.exe` in that same application folder; a renamed copy cannot
  consume an update command.
- `--destination-directory` must name the folder that contains `Update.exe`. The tool uses that
  normalized folder as the destination instead of trusting another caller-selected path.
- Missing, duplicate or unknown arguments make the tool show an information message and stop.

The project has no manifest of its own. The .NET SDK embeds the default manifest (`asInvoker`). Thus `Update.exe` gets the rights of the tray.

## Procedure

`Update/InstallHelper.cs` contains all the logic. The procedure starts when the window opens. The tool holds a named lock for the normalized installation path until the file operation finishes. If an update already holds that lock, a second invocation stops.

Before stopping the application, the tool checks `<install>\.update-in-progress` and `<install>\.update-backup`. A retained apply marker, a nonempty backup or a recovery path the tool cannot inspect stops the new update. The message shows the recovery path. The tool leaves the marker, backup, staging folder and installed files in place. The tool also checks the existing staging tree before stopping the application.

1. **Stop the application.**
   - The tool sets the `Global\CDPIUI_TrayShutdown` event. The tray then exits as from its menu: it stops the components and restores the proxy settings.
   - The tool waits a maximum of 20 s for the tray.
   - The tool stops all remaining `goodbyeDPI`, `CDPIUI` and `CDPIUI_TrayIcon` processes (`Process.Kill`).
   - The tool waits a maximum of 10 s for each process name. If a process continues to run, the tool does not change files.
2. **Stage the files.**
   - The tool checks the selected installation and staging paths for links. It checks the owner and ACL of an existing staging or backup tree before using it. It keeps directories that fail the check. It checks the old `<install>\.update-staging` tree before removing it. If the old staging tree cannot be removed, staging stops.
   - Before it extracts a file, the tool checks the archive limits of the tray (`ArchivePaths.EnsureWithinLimits`): a maximum of 20000 entries, a maximum of 1 GiB of data and a maximum compression ratio of 200 for an entry of 1 MiB or more. If the archive is not within the limits, the tool stops the update. The tray does this check before it starts the tool. The tool does it again, because a package can reach the tool in a different way.
   - The tool creates `.update-staging` with a protected Windows ACL before extracting the package.
   - The tool checks the number of bytes extracted by `ArchivePaths.ExtractToStreamBounded` and `ArchivePaths.ExtractToFileBounded`. It stops the update if an entry exceeds its declared size.
   - The tool reads the archive folders `layers/0/`, `layers/1/`, ... in sequence. The application makes packages with these folders.
   - If the archive has no `layers/` folders, the tool reads the `CDPIUI/` folder. A published patch has this folder.
   - A file in a later layer replaces the same file from an earlier layer.
   - The tool skips `catalog.cat` and each layer’s root `update-manifest.json`. A JSON file with that name in a subfolder remains application data.
   - The tool stops the update if an entry has a rooted path, a `:`, or a path outside the target folder.
   - The tool stops the update if the archive contains no files.
3. **Apply the files.**
   - The tool checks every target, staging and backup path before the first move. It checks each set again before moving the corresponding file into the installation folder.
   - The apply marker name is reserved. Before the first installed-file change, the tool creates and flushes its own marker so the next invocation can detect an interrupted apply.
   - Before moving a staged file, the tool reads and checks the destination permissions. For a replacement, it preserves the existing file’s access rules. For a new file, it uses the permissions inherited from the destination folder.
   - If a file already exists, the tool moves it to the same relative path in `<install>\.update-backup`.
   - The tool moves the staged file into the installation folder. It then applies the access rules at the final path and verifies that the file is protected.
   - The tool does not remove installed files. A patch is differential: it contains only the files that changed. Thus a file that is not in the patch stays in the installation folder.
4. **Roll back after a failure.**
   - If the tool cannot move a file or check or apply its permissions, it undoes the changes in reverse order.
   - The tool checks the recovery paths and each backup file’s permissions before restoring it. It removes newly added files. A failed backup replacement leaves any current file in place.
   - If the restore is incomplete, the status becomes `NoOldVersion`.
   - The error message tells the user to install the application again and lists the marker, backup and staging paths. The tool preserves the marker, both folders and any old update manifest for manual recovery.
   - The tool does not start the application. The window closes after the user closes the error message.
5. **Finish the update.**
   - After a successful apply or a complete rollback, the tool deletes the staging folder and then deletes the backup used by this update.
   - The tool clears its own apply marker after both folders are gone. If cleanup fails, the tool reports the folder and any retained marker, and keeps the remaining recovery files.
   - The tool deletes the `<install>\.update-manifest` file, if it exists. Earlier versions of the tool wrote this file.
   - The tool starts the tray.

### Skipped files

- The tool never stages a `catalog.cat` file from a patch. The catalog of a patch lists only the files of that patch. Thus it does not agree with the installation folder after the next patch.
- The tool does not stage `Update.exe` if `Update.exe` exists at the destination. A patch contains the new updater as `_Update.exe`.

## Manual recovery after an interrupted apply

Close the updater and preserve the marker and any remaining backup, staging files and old manifest in a recovery folder outside the installation directory. Restore a working installation or install into a clean directory. A repair in the same directory can leave the marker in place. After verifying that the repaired application works, move the retained marker out of that installation directory before trying another update. Keep the recovery files until the installation is verified.

## Tray restart

The tool starts `CDPIUI_TrayIcon.exe` from the installation folder with one of these arguments:

| Argument | Condition |
|----------|-----------|
| `--after-patching` | The update is successful. |
| `--after-failed-update` | The tool did not apply the update. The previous files are kept or restored. Causes: the application did not stop, the package is missing, or extraction or apply failed. |

The tray behavior (`CDPIUI.TrayIcon/Program.cs`):

- With either argument, the tray starts the GUI as the desktop user.
- With `--after-failed-update`, the tray shows the `UpdateFailure` notification.
- With `--after-patching`, the tray shows the same notification only if it cannot change the name of `_Update.exe` to `Update.exe`.

If the tray executable is missing or does not start, the tool shows an error message.

## Log

The tool adds lines to `update.log` in the folder of `Update.exe`, which is the installation
folder. Each line starts with `[yyyy-MM-dd HH:mm:ss]`. The tool ignores log write errors.

The MSI uninstall cleanup deletes `update.log`, `.update-manifest`, `.update-staging`,
`.update-backup` and other runtime files (`CDPIUI.TrayIcon/Helper/UninstallHelper.cs`).

## Window

The `Update Assistant` window (`Update/Form1.cs`, `Update/Form1.Designer.cs`) has a fixed size
and no control box. The window uses the font Microsoft Sans Serif 8.25 pt, which was the default
font of .NET Framework (`Application.SetDefaultFont` in `Update/Program.cs`). The default font of .NET 8 is larger.
The window is not DPI-aware, as before (`Application.SetHighDpiMode`). Windows scales it.
The window texts are in English. If the Windows UI language is Russian, they are in Russian (`Update/Strings.cs`). The log lines are always in English.

The window contains these controls:

| Control | Content |
|---------|---------|
| Progress bar | Goes from 0 % to 100 % during extraction. Then it goes from 0 % to 100 % again during the apply step. |
| Status line | `Preparing...`, `Unpacking...`, `Copying files...`, `Finalizing...`, the current file, `Complete` or `Exception happens`. |
| Button (`Cancel`) | Disabled until the procedure completes or fails. Then its text changes to `Close`, and it closes the tool. |

The user cannot close the window while the update runs (`FinishStatus` is `None`). After the
tray starts successfully, the tool closes automatically.

The tool shows an error message box for these errors: the rollback is incomplete, the tray does
not start, or an unexpected exception occurs. The installation thread sends the error to the UI
thread. The window owns the message box. Thus the message box cannot open behind the window.
When the user closes the message box, the tool stops.

## Build

`Update/Update.csproj` is an SDK-style project: `net8.0-windows`, Windows Forms, x64, `win-x64`.
The version (`1.1.0.0`) and the other assembly data are in the project file.

```
dotnet publish Update/Update.csproj -c Release -p:Platform=x64 -r win-x64 --self-contained false -p:PublishSingleFile=true
```

On Linux or macOS, add `-p:EnableWindowsTargeting=true`. `.github/scripts/build_portable.ps1`
uses the same command and copies `Update.exe` into the release layout. The publish folder must
contain only `Update.exe`.

The updater must run while it replaces the application files. The project includes shared source
files directly so it can run without loading `CDPIUI.Shared.dll` from the installation directory.
With `UPDATE_TOOL`, the shared updater code uses the `Update` namespace.

- `Basic/Filesystem/UpdatePackageLayers.cs` defines the package layers.
- `Basic/Filesystem/ArchivePaths.cs` validates archive paths and size limits.
- `Basic/Filesystem/UpdatePackageSeal.cs` defines the one-use seal.
- `Security/PrivilegedPathTrust.cs` checks Windows ownership and access permissions.

## Tests

`CDPIUI.Tests/Tools/UpdateLaunchPolicyTests.cs` tests the sealed package handoff, fixed destination
and command grammar. `CDPIUI.Tests/Tools/UpdateInstallHelperTests.cs` tests the path
checks, archive limits, layer sequence, staging rules (`catalog.cat`, `Update.exe`), apply step and
rollback. The tests do not use the window.
