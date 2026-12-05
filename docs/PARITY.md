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
| Task detail: notes, date, time, time zone, deadline, priority, estimate, labels, project, section | Built | Shown as a side inspector; the Mac uses a popover |
| Repeat rules (daily to yearly, weekday and month options, end, from completion) | Built | |
| Reminders (relative and absolute) | Built | Location reminders and some special kinds are read-only |
| Subtasks, with parent completion and undo | Built | Reorder by buttons or Alt+arrows |
| Blocked by / blocking, waiting on | Built | |
| Complete, reschedule, priority, move, duplicate, delete, Someday; undo | Built | |
| Multi-select and bulk actions | Built | Through the context menu and shortcuts |
| Reorder by hand | Differs | Alt+Up/Down and menu commands; no drag in lists |
| Search within a list; global search and command bar (Ctrl+K) | Built | |
| Board layout | Built, unverified | Dragging cards has never been exercised; no reorder within a column |
| View options (layout, sort, group, show completed, priority) | Built | Stored in the account like the Mac |
| Rich note formatting sheet, "Suggest steps", heading/task switch | Not built | Notes are plain text |

## Calendar and planning

| Feature | Status | Notes |
| --- | --- | --- |
| Calendar: day, 3-day, 5-day, week, month, year, day panel | Built | |
| Multi-day calendar | Differs | Hour grid on Windows; card columns on the Mac |
| Drag to move, resize, create on the calendar | Built, unverified | Arithmetic unit-tested; pointer handling never exercised |
| Device calendar events in the planner | No equivalent | The Mac reads Apple Calendar (EventKit) |
| Today header: day ring, capacity, Now/Next | Built | Drag-to-plan on the ring and "Fix it" are not built |
| Plan Your Day, Schedule My Day, Plan Your Week, Shut Down Day | Built | |
| Weekly Review, Inbox Review, Brain Dump, Smart Reschedule | Built | Weekly Review has no estimates step; its reminder toggle schedules nothing |
| Morning briefing | Not built | |
| Focus timer and Pomodoro, time spent per task | Built | |
| Habits (streaks, check-ins, history) | Built | |
| Insights, Momentum, Project Pulse | Differs | Counted from completion dates; the Mac's activity history is not available |

## Collaboration

| Feature | Status | Notes |
| --- | --- | --- |
| Share a project, invitations, roles, leave | Built, unverified | |
| Assignee on shared tasks | Built, unverified | |
| Shared comments with mentions; Mentions section | Built, unverified | |
| Attachments | Not available | Team-only on the backend, and team projects are hidden as on the Mac's personal workspace |
| Team workspaces | Not built | Hidden |

## Data

| Feature | Status | Notes |
| --- | --- | --- |
| Project templates (save, use, library, export/import) | Built | Workflow starters not ported |
| Import from Todoist and TickTick | Built, unverified | Todoist import calls a backend function that was never invoked |
| Import from Things or Apple Reminders | No equivalent | |
| Backup, restore, encrypted recovery copies | Built | |
| Print (through the browser), CSV export | Built, unverified | |
| Onboarding and starter project | Built | |

## Windows integration

| Feature | Status | Notes |
| --- | --- | --- |
| Single instance, `taskfold://` links, start at sign-in | Built, unverified | |
| Tray icon with today's tasks | Built, unverified | Replaces the Mac menu bar item; no current-task title |
| Global quick add (default Ctrl+Alt+Space) | Built, unverified | |
| Reminder notifications with Complete / Snooze | Built, unverified | Windows toasts; need the Start Menu shortcut the installer creates |
| Completion sound, dark title bar, Mica | Built, unverified | |
| Remembered window size and position | Built | |
| Jump list | Not built | |
| Settings: General, Reminders, Appearance, Account, Privacy | Built | |
| Settings: Agents (automation keys, webhooks, email capture) | Built, unverified | |
| Local agent server (MCP) | Not built | |

## Apple-only features with no Windows counterpart

Widgets, Handoff, Spotlight indexing, Apple Calendar events, location-based reminders, on-device AI features,
and import from Things or Apple Reminders.

## Known behavioural difference

Windows time zone data has no record of Samoa skipping 30 December 2011, so date arithmetic across that day in
`Pacific/Apia` differs from the Apple apps. Four test cases for it are skipped on Windows.
