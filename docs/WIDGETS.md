# Windows widgets and the taskbar badge

## Taskbar badge

The Mac sets no Dock badge (nothing in the Mac source calls `dockTile` or sets an app badge; its "badges" are the Today count in the
menu bar item and the sidebar counts). Windows gets an **optional** overlay on the taskbar button, **off by default**:
Settings > Desktop > "Show today's count on the taskbar icon".

- The number is the one the tray flyout header shows: open tasks due today or overdue (`TaskbarBadge.Count`, Core).
- 1 to 99 as is, "99+" above that, no badge at 0, when signed out, or when the switch is off.
- Screen readers hear "N tasks today". The overlay is `ITaskbarList3::SetOverlayIcon` (works for an unpackaged app); the disc is
  drawn by `BadgeImage` and was looked at off-screen (`--screen=taskbar-badge`).
- It is rewritten when tasks change (debounced) and when the window returns from the tray, because the taskbar button is recreated then.
- Never run on a real taskbar here (the repo rules forbid running the app visibly).

## Widgets

Windows 11 widgets are served by a **widget provider**: a program that Windows starts (COM out-of-process server) and that answers
with Adaptive Cards. That requires **package identity**.

### How it fits together

```
Taskfold.exe  --writes-->  %LOCALAPPDATA%\Taskfold\Widgets\snapshot.json  <--reads--  Taskfold.Widgets.exe (provider)  <--cards-->  Widgets board
 (WidgetPublisher)          every card of all 12 widgets, as data                        (started by Windows)
```

- **Card data** (what each of the 12 widgets shows, with the Mac's wording and rules): `src/Taskfold.Core/Widgets/` and
  `WidgetCardBuilder`, unit tested in `tests/Taskfold.Core.Tests/Widgets`. One `WidgetCard` record describes a widget completely.
- **Template**: `WidgetTemplates` holds one Adaptive Card (schema 1.5) for all 12; the data decides what appears. It also trims rows per
  size (small 2, medium 2, large 7, as on the Mac).
- **Publisher**: `Taskfold.App/Platform/WidgetPublisher.cs` rewrites the snapshot (debounced, only when the content changed, every
  10 minutes so a new day shows). The provider never opens the store, so widgets keep working (as of the last publish) while the app is
  closed. Settings > Desktop > "Hide task names in widgets" swaps names for "Private task".
- **Provider**: `src/Taskfold.WidgetProvider` (`Taskfold.Widgets.exe`, Windows App SDK `Microsoft.Windows.Widgets.Providers`,
  self-contained). Watches the snapshot, answers `CreateWidget`, `OnActionInvoked` ("choose" buttons), `OnCustomizationRequested`.
  It is **not in `Taskfold.slnx`**, so the existing build, unit tests and installer do not depend on it.
- **Preview**: `--capture=<dir> --screen=widgets-medium|widgets-small|widgets-large|widgets-choose|widgets-empty|widget-<Id>` draws every
  card from the same data off-screen (`WidgetCardView`). It is an approximation of the board, not Windows' own Adaptive Card renderer.

### Why a sparse package

| | Sparse MSIX ("package with external location") | Full MSIX |
| --- | --- | --- |
| Existing Inno Setup installer and its CI smoke test | Unchanged: it still installs to `%LOCALAPPDATA%\Programs\Taskfold` | Replaces it; auto-update, shortcuts, `taskfold://`, jump list AUMID and toasts all change |
| Per-user, no admin | Yes | Yes |
| Portable zip | Unaffected (no widgets) | Unaffected |
| Gives identity to | The provider (and anything declared in the manifest) | Everything |

Sparse keeps the installer and the app's behaviour as they are and adds identity only where widgets need it, so it was chosen. The
package holds just `AppxManifest.xml` and its assets (`packaging/widgets`). **Unverified risk:** this was written from Microsoft's
documentation and has never been registered on a real machine. If the widgets host refuses a sparse package, the fallback is a full
MSIX around the same provider and manifest (change the manifest `Executable` paths and drop `AllowExternalContent`).

### What CI produces

The `widgets` job in `.github/workflows/build.yml` (after the main job, so the installer job is untouched) publishes the provider for
x64 and arm64, builds `Taskfold-Widgets-<version>-unsigned.msix` with `makeappx` (screenshots are the off-screen previews), unpacks it
to check the 12 definitions and the screenshot, and starts the provider outside Windows' host to check it exits cleanly.
Artifact: `Taskfold-widgets-unsigned`.

### What is still needed (nothing here is done)

1. **A code-signing certificate.** Windows refuses an unsigned package unless the machine is in developer mode. The certificate's subject
   must equal the manifest `Publisher` (pass `-Publisher` to `Build-WidgetPackage.ps1`), then sign with
   `signtool sign /fd SHA256 /f <cert.pfx> /p <password> Taskfold-Widgets-<ver>.msix`. Users must trust the certificate (a public CA
   certificate, or Trusted Publishers for a private one). Add the certificate to CI as a secret; none is in this repository.
2. **Register the package at install time.** Nothing in `installer/Taskfold.iss` does this yet. After signing: copy `Taskfold.Widgets.exe`
   and its folder next to `Taskfold.exe`, ship the `.msix`, and run
   `Add-AppxPackage -Path Taskfold-Widgets.msix -ExternalLocation "{app}"` (PowerShell, per user) from the installer; remove it with
   `Get-AppxPackage Taskfold.Widgets | Remove-AppxPackage` on uninstall. The installer smoke test would then also check the registration.
3. **Developer machines** can skip signing: turn on developer mode, copy the provider output next to `Taskfold.exe` and run
   `packaging/widgets/Register-Widgets.ps1`.
4. **Try it on Windows 11** (Win+W > Add widgets): the provider COM activation, the sparse identity, the Adaptive Card rendering at each
   size, the "choose" buttons and "Customize widget" are all untested. Card text that does not fit (the board clips) will need tuning.
5. The Windows widgets board needs Windows 11 22621 or later and the Windows Web Experience Pack.

### Differences from the Mac widgets

- **Focus session** shows the time the session ends (and "Session finished" afterwards), not a live countdown: Adaptive Cards cannot tick.
- **My list, Pinned note, Project pulse** are chosen with buttons on the card ("Customize widget" shows them again), not an edit sheet.
- **Deadline radar** (7 days), **A small window** (25 minutes, ready tasks) and **Day capacity** (today) use the Mac's defaults. The board
  has no per-widget options for the budget, window or day yet.
- **Project pulse** counts completions from the tasks' `completed_at` (last 7 days), not from the recorded activity history.
- **Inbox reset** opens Inbox (the guided review is the app's), **Week ahead** has a text chart of block characters.
- Checking a task off from a widget is not offered: Adaptive Card actions on the board cannot write to the store without the app.
- The Mac's three Control Center controls have no Windows equivalent. No widget kind is impossible on the Windows board.
