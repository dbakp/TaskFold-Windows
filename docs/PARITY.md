# Feature parity with the Mac app

How to read the status column:

- **Built** – implemented; logic covered by unit tests and/or the off-screen self test; screen rendered off-screen
  and looked at. Not yet used by a person on Windows.
- **Built, unverified** – implemented and compiled, but the behaviour could not be exercised on a Mac or
  off-screen (Windows APIs, pointer drags, calls to the real backend).
- **Differs** – works, but not the way the Mac does it.
- **Not built** – missing.
- **No equivalent** – depends on Apple technology with no Windows counterpart.

The full Mac feature list this was checked against is in [MAC_FEATURE_INVENTORY.md](MAC_FEATURE_INVENTORY.md).

## Account and sync

| Feature | Status | Notes |
| --- | --- | --- |
| Email sign-in, sign-up with code, password reset | Built, unverified | Tested against a fake backend only |
| Google sign-in | Built, unverified | Opens the browser, returns through `taskfold://auth/callback`; needs the installed protocol handler |
| Cloud sync, offline queue, conflict rules, realtime | Built, unverified | Ported from the Mac with its tests; never run against the hosted backend |
| Use without an account (local workspace) | Built | |
| Bring local tasks into the account after sign-in | Built | Prompt flow not exercised end to end |
| Session stored securely | Built, unverified | DPAPI per Windows user |
| Change email, password, display name, avatar | Built, unverified | |
| Delete account (two-step) | Built, unverified | |

## Tasks and lists

| Feature | Status | Notes |
| --- | --- | --- |
| Inbox, Today, Upcoming, All, Completed, Someday, Assigned to me | Built | |
| Projects with sections and sub-projects, labels, saved filters, favorites | Built | |
| Quick entry (dates, times, priority, `#project`, `@label`, repeat, estimate) with chips | Built | Same grammar and tests as the Mac |
| Completion menus while typing (`#`, `@`, `+`, dates) | Built | |
| Task detail: notes, date, time, time zone, deadline, priority, estimate, labels, project, section | Built | Side inspector (the Mac uses a popover); Ctrl+O detaches it to a window; menu with Indent, Outdent, Duplicate, Move, Delete |
| Repeat rules (daily to yearly, weekday and month options, end, from completion) | Built | |
| Reminders (from plan, fixed time, repeating, interval) | Built | Holiday policies and place reminders can be created and edited (rows below) |
| Swipe actions on task rows (Complete, Tomorrow, Edit; left and right edges; full swipe) | Built, unverified | Same state machine, thresholds and Settings as the Mac, unit-tested in Core. Precision-touchpad two-finger horizontal scroll and touch or pen drag; mouse drags still start row drag and drop. Never run with a real touchpad, touch screen or pen: headless tests drive the wheel path, touch and pen reach the same engine through pointer events. Whether the touchpad is set to natural scrolling is read from the registry (assumed value layout), with a Settings switch to reverse the direction |
| Holiday reminder policies (Skip holidays) | Built, unverified | Country calendars from the public Nager.Holidays service (no key; only country and year are sent) or a reviewed all-day .ics file; review dialog, default country in Settings, later years loaded in the background. Parsing and rules are ported from the Mac and unit-tested; the live service was never called from here, so the real response shape is untested |
| Place reminders (arrive or leave a saved place) | Built, unverified | Places are entered as latitude, longitude and radius, or filled from Windows location; no address search (it would need a hosted key). Windows offers no geofence to an unpackaged app, so while a reminder is armed and Taskfold runs, the position is read once a minute and a distance check decides. Reminders do not fire while Taskfold is closed, and small radii can be missed. Never run against real Windows location. Rows use the Mac's shared format, bound to this device |
| Subtasks, with parent completion and undo | Built | Reorder by drag, buttons or Alt+arrows |
| Blocked by / blocking, waiting on | Built | |
| Complete, reschedule, priority, move, duplicate, delete, Someday; undo | Built | |
| Multi-select and bulk actions | Built | Through the context menu and shortcuts |
| Reorder by hand | Built, unverified | Drag rows or a selection with a drop line; drop on section, day, This Evening and sidebar targets; sidebar projects, filters and favorites reorder by drag. Alt+Up/Down and menu commands remain. Driven by simulated input only, never a real mouse |
| Search within a list; global search and command bar (Ctrl+K) | Built | |
| Board layout | Built, unverified | Drag between columns and reorder within a column; card menu has Move Up/Down. No Escape cancel or auto-scroll while dragging |
| View options (layout, sort, group, show completed, priority) | Built | Stored in the account like the Mac |
| Rich notes and "Format notes…" sheet | Built | Same stored text as the Mac; rendered when not editing; link page titles are not fetched |
| Pinned notes | Built | Printing or exporting a note is not built |
| Task or Heading, "Make it a Task" | Built | A task made on Windows cannot become a heading until it has synced once |
| "Suggest steps" | No equivalent | The Mac uses Apple's on-device model; no cloud AI call was added |

## Calendar and planning

| Feature | Status | Notes |
| --- | --- | --- |
| Calendar: day, 3-day, 5-day, week, month, year, day panel | Built | |
| Multi-day calendar (3-day, 5-day, week) | Built | Card columns as on the Mac; the view switcher shows 3-day and 5-day as "Week" (reachable from menu commands and settings) |
| Drag to move, resize, create on the calendar | Built, unverified | Arithmetic unit-tested; pointer handling never exercised |
| Calendar events in the planner | Differs | Subscribed calendars by .ics address or file (Outlook, Google, iCloud published links), shown in Day view, the Today ring, briefing and planning rituals. The Mac reads Apple Calendar and signs in to Google/Outlook directly; neither is available here. Real fetching never exercised |
| Today header: day ring, capacity, Now/Next, Plan Into the Ring, Fix it | Built | Plan tray sits under the header; "Fix it…" applies directly with Undo |
| Plan Your Day, Schedule My Day, Plan Your Week, Shut Down Day | Built | |
| Weekly Review, Inbox Review, Brain Dump, Smart Reschedule | Built | Weekly Review reminder is delivered as a Windows toast (unverified) |
| Morning briefing and wrap-up cards | Built | |
| Focus timer and Pomodoro, time spent per task | Built | |
| Habits (streaks, check-ins, history) | Built | |
| Insights, Momentum, Project Pulse | Built, unverified | Computed from the account's activity history like the Mac; reading that history from the real backend was never exercised |
| Goals editor and vacation mode | Built | The Mac's review dialog for goals edited on two devices is not built |

## Collaboration

| Feature | Status | Notes |
| --- | --- | --- |
| Share a project, invitations, roles, leave | Built, unverified | |
| Assignee on shared tasks | Built, unverified | |
| Shared comments with mentions; Mentions section | Built, unverified | |
| Files on tasks | Built, unverified | List, open, save a copy. Adding files is switched off, as it is on the Mac; no delete (the Mac has none) |
| Audio comments | Built, unverified | Playback and recording on personal tasks; Windows audio code never run |
| Team projects: see, create, edit and delete tasks | Built, unverified | Only appear when the service enables teams for the account; it is off by default, so ordinary accounts see none on any device. Details in [TEAMS.md](TEAMS.md) |
| Team projects: complete, batch-edit, move or assign tasks; organisation, management, team templates and workflow runs | Not built | Refused with a message pointing to the Mac or iPhone app |

## Data

| Feature | Status | Notes |
| --- | --- | --- |
| Project templates (save, use, library, export/import, workflow starters) | Built | |
| Import from Todoist and TickTick | Built, unverified | Todoist import calls a backend function that was never invoked |
| Import from Things or Apple Reminders | No equivalent | |
| Backup, restore, encrypted recovery copies | Built | |
| Print (through the browser), CSV export | Built, unverified | |
| Onboarding and starter project | Built | |

## Windows integration

| Feature | Status | Notes |
| --- | --- | --- |
| Single instance, `taskfold://` links, start at sign-in | Built, unverified | |
| Tray icon with today's tasks and the current task | Built, unverified | Replaces the Mac menu bar item |
| Global quick add (default Ctrl+Alt+Space) | Built, unverified | |
| Reminder notifications with Complete / Snooze | Built, unverified | Windows toasts; need the Start Menu shortcut the installer creates |
| Completion sound, dark title bar, Mica | Built, unverified | |
| Remembered window size and position | Built | |
| Jump list (New Task, Today, Inbox, Upcoming, Search, Focus, projects) | Built, unverified | |
| Settings: General, Reminders, Appearance, Account, Privacy | Built | |
| Settings: Agents (automation keys, webhooks, email capture) | Built, unverified | |
| Local agent server (MCP) | Built, unverified | `Taskfold.exe --mcp` helper talking to the app over a per-user pipe; nine tools, bulk-change confirmation, "added by" mark, activity log with Undo; off by default. Protocol unit-tested; never used by a real agent on Windows |

## Apple-only features with no Windows counterpart

Widgets, Handoff, Spotlight indexing, reading the device calendar, Google/Outlook calendar sign-in,
on-device AI features (including "Suggest steps"), a share target, and import from Things or Apple
Reminders.

## Known behavioural difference

Windows time zone data has no record of Samoa skipping 30 December 2011, so date arithmetic across that day in
`Pacific/Apia` differs from the Apple apps. Four test cases for it are skipped on Windows.
