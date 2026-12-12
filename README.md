# Taskfold for Windows

A native Windows desktop app for Taskfold. It signs in to the same account as the Mac, iPhone and iPad apps and
syncs through the same cloud backend, so a change made on one device shows up on the others.

- **UI:** Avalonia 12 on .NET 10 (Fluent look, Mica and dark title bar on Windows 11).
- **Core:** `src/Taskfold.Core` is a UI-free port of the Mac app's logic (sync, quick entry, recurrence, filters,
  planning, reminders). It has no dependency on the UI toolkit, so a different shell could reuse it.
- **Status:** built and tested on a Mac and on GitHub's Windows runners. **It has not yet been used by a person
  on a Windows PC.** See [What is not verified](#what-is-not-verified).

## Install on a Windows PC

1. Download `Taskfold-Setup-<version>-x64.exe` (or `-arm64` for ARM PCs) from the latest
   [release](https://github.com/dbakp/TaskFold-Windows/releases/latest) and run it. It installs for your user only, so no
   admin rights are needed. It adds a Start Menu entry, reminders as notifications and `taskfold://` links, and
   optionally a desktop shortcut and start at sign-in. Uninstall it from *Settings > Apps*; your tasks in
   `%LOCALAPPDATA%\Taskfold` are kept.
2. Prefer no installer? The same release has a portable zip. Unzip it and double-click `Taskfold.exe`, or register it
   with `pwsh scripts/install.ps1 -SourceDir <unzipped folder>` (`scripts/uninstall.ps1` removes it).

The builds are not code-signed yet, so Windows SmartScreen warns the first time: choose *More info > Run anyway*.

To publish a release, push a version tag, for example `git tag v0.2.0; git push origin v0.2.0`. The **Build**
workflow then builds, tests, makes the installers (`installer/Taskfold.iss`, Inno Setup) and attaches them to a
GitHub release.

## Build from source

Needs the .NET 10 SDK. Works on Windows and on macOS (the Mac build is for development and off-screen checks).

```bash
dotnet test Taskfold.slnx
```

```bash
dotnet publish src/Taskfold.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish/win-x64
```

On a Mac, pass `-f net10.0` to `dotnet build`/`run` for the app project.

### Off-screen checks (no window is shown)

```bash
dotnet run --project src/Taskfold.App -f net10.0 -- --smoke-test --self-test
```

```bash
dotnet run --project src/Taskfold.App -f net10.0 -- --capture=out --dark
```

`--self-test` drives the real views and the write path against a throwaway local workspace. `--capture` renders
every screen to PNG files from invented fixture data. Neither contacts the backend.

## How sync works

The app talks to the same hosted backend as the Apple apps, with the same public client key. The protocol is
written down in [docs/SYNC_PROTOCOL.md](docs/SYNC_PROTOCOL.md): sign-in (email and password, or Google in the
browser returning through `taskfold://auth/callback`), full reads of each table, an offline queue of changes that
is replayed in order, conflict rules for tasks edited on two devices, and a realtime channel that tells the app
when to fetch. The session is stored encrypted for the Windows user (DPAPI). "Use without an account" keeps
everything on the PC.

## Layout

| Path | Contents |
| --- | --- |
| `src/Taskfold.Core` | Logic and sync, no UI. Map of the API: `src/Taskfold.Core/API.md` |
| `src/Taskfold.App` | The Avalonia app: `Views/`, `Services/` (host, actions, shell), `Platform/` (Windows integration), `Preview/` (off-screen checks) |
| `tests/Taskfold.Core.Tests` | xunit tests, many ported from the Mac app's tests and shared fixtures |
| `docs/` | Sync protocol, Mac feature inventory, guide for building screens |
| `scripts/` | Per-user install and uninstall |
| `src/Taskfold.WidgetProvider`, `packaging/widgets` | The Windows widgets provider and its sparse MSIX package (built by CI, unsigned): see [docs/WIDGETS.md](docs/WIDGETS.md) for what signing and registration still need |

## Setting up Google and Outlook calendar sign-in (owner steps)

Taskfold ships **without** any OAuth client ID. Until the owner of a build registers the two apps below and supplies
the IDs, the Settings > Calendars buttons read "Not set up in this build" and nothing is sent anywhere. Sign-in is the
OAuth 2.0 authorization code flow with PKCE: Taskfold opens the system browser, listens for the redirect on
`http://127.0.0.1:<random port>/`, and keeps only the refresh token, encrypted with Windows DPAPI for the current user
(`%LOCALAPPDATA%\Taskfold\Secrets`). Reading uses read-only scopes. Write scopes are requested only when a person
turns on "Show time blocks in Calendar".

**Google (Calendar API)**

1. In the Google Cloud console create a project and enable the **Google Calendar API**.
2. Configure the **OAuth consent screen** (External is fine). Add the scopes
   `https://www.googleapis.com/auth/calendar.readonly` and `https://www.googleapis.com/auth/calendar.events`.
   While the app is in "Testing", add each person as a test user; Google expires refresh tokens after 7 days in that
   state. For general use, publish the app and complete Google's verification for these sensitive scopes.
3. Under **Credentials** create an **OAuth client ID** of type **Desktop app**. Desktop clients accept a loopback
   redirect on any port, so no redirect URI is entered.
4. Give Taskfold the **Client ID** and the **Client secret** (Google requires the secret in the token request for
   desktop clients; it is not confidential).

**Microsoft (Outlook, Microsoft 365, Outlook.com, through Microsoft Graph)**

1. In the Microsoft Entra admin center open **App registrations > New registration**. Supported account types:
   **Accounts in any organizational directory and personal Microsoft accounts**.
2. Under **Authentication > Add a platform** choose **Mobile and desktop applications** and add the redirect URI
   `http://127.0.0.1` (Microsoft ignores the port for loopback redirects; if the portal will not accept the literal
   address, add it in the manifest). Turn on **Allow public client flows**.
3. Under **API permissions > Add a permission > Microsoft Graph > Delegated** add `Calendars.Read`,
   `Calendars.ReadWrite` and `offline_access`. Some organizations require an administrator to consent; publisher
   verification helps for multi-tenant use.
4. Give Taskfold the **Application (client) ID**. No secret is needed (public client).

**Supplying the IDs.** Either set environment variables (they win) or put a file next to `settings.json`:

| Environment variable | Meaning |
| --- | --- |
| `TASKFOLD_GOOGLE_CLIENT_ID`, `TASKFOLD_GOOGLE_CLIENT_SECRET` | Google desktop client |
| `TASKFOLD_MICROSOFT_CLIENT_ID` | Microsoft application (client) ID |
| `TASKFOLD_MICROSOFT_TENANT` | Optional authority; default `common` (use `organizations` or a tenant ID to restrict) |

```json
{
  "google":    { "clientId": "...", "clientSecret": "..." },
  "microsoft": { "clientId": "...", "tenant": "common" }
}
```

The file is `%LOCALAPPDATA%\Taskfold\oauth-clients.json` (or `oauth-clients.json` in `TASKFOLD_DATA_DIR`). Restart Taskfold
after changing either. Taskfold never logs IDs, tokens or addresses.

## Feature parity with the Mac app

See [docs/PARITY.md](docs/PARITY.md) for the feature-by-feature table, including what differs and what has no
Windows equivalent.

## What is not verified

- Nothing has been run interactively on Windows. CI builds for x64 and ARM64, runs the unit tests, launches the
  app off-screen and runs the self test on a Windows runner.
- Signing in to the real backend from this app, and a round trip with another device, have not been tried.
  Sync is covered by tests against a fake backend built from the protocol document.
- Windows-only code has only been compiled: toast reminders, the global quick-add hotkey, the tray icon, the
  single-instance hand-off, registry entries (`taskfold://`, start at sign-in), title-bar styling and sounds.
- Pointer interactions (dragging tasks, calendar blocks and board cards) are tested through simulated input and
  unit-tested arithmetic, never with a real mouse or touch screen.
- The local agent server, jump list, audio playback and recording, and fetching subscribed calendars over the
  network have not been exercised on Windows.
- Team projects only appear for accounts where the service has teams switched on; that path is tested against
  recorded fixtures from the Mac app only.
- The Windows widgets and the taskbar count badge have never been seen on a real widgets board or taskbar. The widgets package is unsigned and not registered by the installer; [docs/WIDGETS.md](docs/WIDGETS.md) lists what is still needed.
