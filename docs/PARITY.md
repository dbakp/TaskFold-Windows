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
| Inbox, Today, Upcoming, All, Completed, Someday, Assigned to me | Built | Someday has an "Add an idea for someday" row, and the row, Ctrl+N and the composer all create Someday ideas (undated, listed in Someday, one undo step). A "Review Someday" card (Review, Not now, Done reviewing) shows above the list when ideas have waited more than 30 days and the last review (this device only) is a week old. The subtitle reads "N ideas" |
| Projects with sections and sub-projects, labels, saved filters, favorites | Built | |
| Quick entry (dates, times, priority, `#project`, `@label`, repeat, estimate) with chips | Built | Same grammar and tests as the Mac. Recognised words (p1-p4, dates, times, repeats, #project, /section, @label, +person, reminders) are marked live in every title field (quick add, inline composer, board, calendar day, tray, subtask) and, in the task editor title, move into the properties on Enter or leaving the field (shared tasks keep team-owned words in the title). The quick add window and the inline capture share one interactive chip bar (`Controls/ComposerChips`, logic in Core `QuickComposer`): each recognised token is a tinted chip whose x declines it (the words stay as plain title text), date, priority, labels, reminder, project and section chips open pickers (a typed #project and /section are chips too, with an x that keeps the words as text; +person shows as a chip), and a value picked by hand wins over a typed one. Footer "Adds to Inbox · Today"; after adding, "Added to X" on the strip and the new row is scrolled to and flashed. Enter adds and closes (inline capture selects the new task), Ctrl+Enter or Shift+Enter adds and keeps it open, as on the Mac. Not done: the board add box and calendar day add keep plain read-only marking; no deadline/estimate pickers in the chip bar; backslash and quotes keep words literal |
| Completion menus while typing (`#`, `@`, `+`, dates) | Built | |
| Task detail: notes, date, time, time zone, deadline, priority, estimate, labels, project, section | Built | Opens in a 440 px popover (pinned header, one scroller, property rows that open pickers beside the row, inline notes, subtask list, comment composer with mic; Duplicate, Someday and Delete in the ... menu) beside the task's row, like the Mac (a click opens it without taking the keyboard, Enter, double-click and Ctrl+E focus the title; it follows the selection, Ctrl+Down/Up step through tasks, Esc or a click elsewhere closes and saves); Ctrl+O detaches it to a window; Ctrl+Shift+Enter or the expand button opens a 720 px centred view over a scrim; menu with Indent, Outdent, Duplicate, Move, Delete. Several selected tasks open the batch editor instead (see Multi-select and bulk actions) |
| Repeat rules (daily to yearly, weekday and month options, end, from completion) | Built | |
| Reminders (from plan, fixed time, repeating, interval) | Built | Holiday policies and place reminders can be created and edited (rows below) |
| Swipe actions on task rows (Complete, Tomorrow, Edit; left and right edges; full swipe) | Built, unverified | Same state machine, thresholds and Settings as the Mac, unit-tested in Core. Precision-touchpad two-finger horizontal scroll and touch or pen drag; mouse drags still start row drag and drop. Never run with a real touchpad, touch screen or pen: headless tests drive the wheel path, touch and pen reach the same engine through pointer events. Whether the touchpad is set to natural scrolling is read from the registry (assumed value layout), with a Settings switch to reverse the direction |
| Holiday reminder policies (Skip holidays) | Built, unverified | Country calendars from the public Nager.Holidays service (no key; only country and year are sent) or a reviewed all-day .ics file; review dialog, default country in Settings, later years loaded in the background. Parsing and rules are ported from the Mac and unit-tested; the live service was never called from here, so the real response shape is untested |
| Place reminders (arrive or leave a saved place) | Built, unverified | Places are entered as latitude, longitude and radius, or filled from Windows location; no address search (it would need a hosted key). Windows offers no geofence to an unpackaged app, so while a reminder is armed and Taskfold runs, the position is read once a minute and a distance check decides. Reminders do not fire while Taskfold is closed, and small radii can be missed. Never run against real Windows location. Rows use the Mac's shared format, bound to this device |
| Subtasks, with parent completion and undo | Built | Reorder by drag, buttons or Alt+arrows |
| Blocked by / blocking, waiting on | Built | Blocked tasks are hidden from Today and Upcoming, with View ▸ Show blocked tasks (kept per device) to list them again. |
| List row: hover actions (Schedule, "…"), clickable date with popover, date colours, indicators, parent line, note preview, Untitled task, Density | Built, unverified | The date popover offers Today, Tomorrow, This weekend, Next week, Someday, No date and a calendar. Hover actions are always reserved (58 px), so rows never shift; they are real buttons, reachable by Tab, and "Change date…" (Ctrl+Shift+T) opens the popover for the selected task. Indicators: reminder, comments, attachments, blocked or waiting, estimate, repeating. Checked in headless renders only |
| List headers: Overdue Reschedule and collapse, Upcoming day ring, load and Day off, quiet runs, project "+" and Add section | Built, unverified | Collapsed days, sections and This Evening are remembered per list on this device (list.collapsedGroups, like the Mac's mac.collapsedProjectSections) and survive a restart; Overdue is stored per list in the synced view_preferences.overdue_collapsed. Uses the same planning logic as Today. Empty Upcoming days now get headers (folded into one quiet line when they run). Headers show their actions on hover or focus |
| Complete, reschedule, priority, move, duplicate, delete, Someday; undo | Built | |
| Multi-select and bulk actions | Built | Through the context menu and shortcuts. Several selected tasks + Enter, Ctrl+E or a double-click open the batch editor (the Mac's BatchTaskEditor) in the task card: "N tasks", When, Deadline (opens Edit deadlines), Priority, Project and Tags pickers showing "Mixed" where values differ, Complete/Reopen N, Duplicate, Delete; each pick is one undo step. No Estimate row yet. Ctrl+D duplicates the whole selection (also in the task card), Backspace no longer deletes (Delete only), Esc with nothing open clears the selection, header, "New task" and empty rows are skipped by the arrows and never selected |
| Keyboard routing and the inline capture | Built | F1 (Help) and F2 (rename; from the list it opens the task) work; Ctrl+Z/Ctrl+Y/Ctrl+Shift+Z in a text box edit the text, not the tasks; Ctrl+Enter in a multi-line box (comment, notes) is not "Complete task". Capture keeps its text per list (Esc, another section) and restores it with "Draft restored · Clear"; a quick second Enter adds once; "New task" keeps the scroll position (the card scrolls into view only when out of it); a double-click on a header opens capture and leaves it as it was; the wheel keeps the task card until its row scrolls away; the undo strip waits while hovered or focused |
| Motion and feedback | Built | A completed row lingers 0.45 s (CraftMoments) checked and dimmed in place, then fades and collapses over 260 ms (no 3D fold); clicking the ring or Ctrl+Z while it lingers undoes it. Check fill animates and uses the project colour; the strip slides in/out, names the task and destination ("Completed “X”", "Moved 3 tasks to Work") with a Ctrl+Z hint; chevron turns; empty states fade in. Reduced motion (Windows animation effects off) makes all of it instant. Tray flyout lingers, offers Undo, and says "Added to Today". Hovering a Today row lifts its ring segment. A completed Today row sends a small mark (400 ms, eased arc, overlay layer, at most 3 for a bulk change) from its ring into the Today ring, whose segment then eases to its done look (and back on undo); the ring pulses on the landing when the day closes. No flight with reduced motion, with the ring hidden, or when the row is off screen. Ring-close sound unchanged |
| One right-click task menu in every view | Built | Shared `TaskMenu` (Open, Open in a window, Complete, Schedule incl. Pick a date, Priority, Move to, deadlines/estimates, Duplicate, Copy title, Copy link, shared-task review, Delete) used by the list, board, week/day columns, time grid, month chips, day panel, finder results and the tray flyout rows (right-click and a hover "…"). Copy link puts `taskfold://task/<id>?account=<account>` (the Mac's deep-link format, which has no menu item of its own and does not tell shared tasks apart) on the clipboard and toasts "Link copied"; opening one through the registered scheme opens the task, refuses a link made under another account and says when the task is gone |
| Edit deadlines / Edit estimates for a selection | Built | Task menu, context menu, command bar; Ctrl+Alt+Shift+D for deadlines (the Mac's Cmd+Option+Shift+D). Set or clear, one undo step. Personal tasks only: the Mac's shared-task review step is not built (no shared-task batch admission here) |
| Add multiple tasks… | Built | File menu and command bar. Same two steps as the Mac (lines, destination, recognize toggle, then a review with editable titles and include checkboxes), one undo step. No dictation (the Mac has a Dictate button) |
| Links: page titles, hover preview, Open / Copy link / Share | Built, unverified | Titles are fetched (HTML title only, 8 s, 256 KB, public http/https only, no cookies) and cached; they load on their own only for your own tasks in private projects, otherwise through Load page title. Shown in the task's Links section and in notes. The hover card shows title, host and address (the Mac's card also shows the page image). Share uses the Windows share sheet through IDataTransferManagerInterop and falls back to copying; never exercised on a real window. Task rows keep the typed title. No setting turns it off (the Mac has none) |
| Reorder by hand | Built, unverified | Drag rows or a selection with a drop line; drop on section, day, This Evening and sidebar targets; sidebar projects, filters and favorites reorder by drag. Alt+Up/Down and menu commands remain. Driven by simulated input only, never a real mouse |
| Search within a list; global search and command bar (Ctrl+K) | Built | |
| Board layout | Built, unverified | Drag between columns and reorder within a column; card menu has Move Up/Down. No Escape cancel or auto-scroll while dragging. Cards and the calendar's week cards, blocks, month chips, all-day chips and day-panel rows now share the list row's parts (`Views/Rows/TaskCardParts`, `Models/TaskIndicators`): hover fill, Schedule and "..." on hover/focus (space kept), clickable date in the five nearness colours, indicators, "↳ Parent", subtask count, project-colour done ring, completion linger with re-click undo and fold, a new card scrolled to and flashed, board scroll position kept across rebuilds. Month and all-day chips and blocks have the "..." only; the month chip has no ring. Columns collapse and expand from a chevron on the header (kept per board in the device settings, `board.collapsed.<board key>`). Cards select like list rows: Ctrl+click toggles, Shift+click picks a range, Ctrl+Shift+click adds a range; arrows move and select, Shift+arrows extend, Ctrl+arrows move without selecting, Ctrl+Space picks, Ctrl+A selects the column, Esc clears, Enter opens (several: the batch editor), Space completes, Delete deletes. The menu of a selection has the list's multi-select items plus "Edit N tasks…"; dragging a selected card carries the whole selection. The selection and keyboard position survive the rebuild after each change. `BoardView.ActiveSelection` and `WorkspaceView.SelectedTasks` give commands the board's selection |
| View options (layout, sort, group, show completed, priority) | Built | Stored in the account like the Mac |
| Rich notes and "Format notes…" sheet | Built | Same stored text as the Mac; rendered when not editing; link page titles are not fetched |
| Pinned notes | Built | "Print note…" opens the print review for the note (formatted text, no task details) |
| Task or Heading, "Make it a task" | Built | A task made on Windows cannot become a heading until it has synced once |
| "Suggest steps" | No equivalent | The Mac uses Apple's on-device model; no cloud AI call was added |

## Calendar and planning

| Feature | Status | Notes |
| --- | --- | --- |
| Calendar: day, 3-day, 5-day, week, month, year, day panel | Built | |
| Multi-day calendar (3-day, 5-day, week) | Built | Card columns as on the Mac; the view switcher shows 3-day and 5-day as "Week" (reachable from menu commands and settings) |
| Drag to move, resize, create on the calendar | Built, unverified | Arithmetic unit-tested; pointer handling never exercised |
| Quick add to a day (month cell "+" and double click, week column "+", day panel "+ Add task", Day header, N / Ctrl+N) | Built | Inline field with the day prefilled; natural language through the composer's parser; Enter adds and stays open, Esc cancels, clicking away adds what was typed (an empty field just closes). Ctrl+N adds to the selected day while the calendar shows (the toolbar "+" still opens the global quick add). Self-tested with synthetic input |
| Calendar events in the planner | Differs | Subscribed calendars by .ics address or file (Outlook, Google, iCloud published links), shown in Day view, the Today ring, briefing and planning rituals. The Mac reads Apple Calendar, which has no Windows counterpart. Real fetching never exercised |
| Google and Outlook calendar sign-in and reading | Built, unverified | Settings > Calendars: sign in in the system browser (OAuth code + PKCE, loopback redirect), read-only scopes (Google `calendar.readonly`, Graph `Calendars.Read`), per-calendar switches, events merged beside the .ics ones under the same busy/title rules. Refresh token in the DPAPI vault; client IDs from environment or `oauth-clients.json`, never in source, and the button reads "Not set up in this build" without one. Requests, paging, decoding and token handling unit-tested against fakes; never run against the real Google or Microsoft services (owner must register the apps, see the README) |
| Show time blocks in Calendar (write and read back) | Built, unverified | Opt-in. Planned tasks (start time and duration, today + 13 days) become events in a chosen Google or Outlook calendar (Outlook can create a "Taskfold" calendar; Google needs a chosen one). Mapping, create/update/delete plan, duplicate convergence, ledger and read-back of moved, resized or deleted events ported from the Mac with unit tests. Write scopes (`calendar.events`, `Calendars.ReadWrite`) are requested only when switched on. Differs: no change notification from the cloud, so the calendar is read back every 3 minutes and shortly after each task change; events are marked in their notes, not a URL field |
| Day view time blocking: Schedule a task, drops, block keys and menu | Built, self-tested | Header "Schedule" menu > "Schedule a task…" and a click on an empty slot open a searchable chooser (title or project, 40 at a time, "For <time>") then the Mac's form (Start, Fixed time, Set an estimate, overlaps); Save is one undoable edit. All-day chips and day-panel rows drag onto the hour grid (dashed 15-minute preview with the start time, edge auto-scroll; release off the grid does nothing; a click still opens the task). Blocks: Up/Down move 15 minutes, Shift+Up/Down add or remove 15 minutes, Delete moves to all day, Enter opens, Space completes; right click and "…" add Schedule…, 15 minutes earlier/later, Add/Remove 15 minutes and Move to all day to the shared menu; all-day chips get Schedule…. Differs: a click on an empty slot now opens the chooser (as on the Mac) so the old double-click-to-create is gone (drag a slot to create); the chooser snaps a slot to 15 minutes where the Mac uses the hour line; Week/3-day/5-day are card columns with no hour grid, so there is nothing to drop on there. Tested with headless mouse and keys (`TASKFOLD_SELFTEST_ONLY=timeblock`) |
| Schedule my day on the Day grid | Built, self-tested | "Schedule my day" button on a Day view of today (and Plan > Schedule my day, Ctrl+Alt+S, while one shows) draws the proposal as dashed ghost blocks on the grid: drag (5-minute steps, clamped into working hours), Up/Down 15 minutes, Delete takes one out, Enter applies (one undo group), Esc or Discard drops it; strip with headline, overlap notice + Re-fit, This Evening option, and "Didn't fit" tasks each with Tomorrow and Someday links (also added to the dialog). Differs: ghosts overlay the real blocks instead of sharing their lanes; no "Writes to <calendar>" footer |
| Today header: day ring, capacity, Now/Next, Plan into the ring, Fix it | Built | Plan tray sits under the header; "Fix it…" applies directly with Undo |
| Plan Your Day, Schedule My Day, Plan Your Week, Shut Down Day | Built | |
| Weekly Review, Inbox Review, Brain Dump, Smart Reschedule | Built | Weekly Review reminder is delivered as a Windows toast (unverified) |
| Voice capture: "Talk it out" live sheet and "Dictate tasks" | Built, unverified | Mic in the quick-add composer, Task menu (Ctrl+Alt+M), command bar, Dictate in Brain dump. Splitting at pauses and cue words, Quick Add reading and review are unit- and self-tested over a scripted speech engine. The Windows engine (`Windows.Media.SpeechRecognition` dictation) has never run against a real microphone. Differences from the Mac: dictation is recognised online by Windows (the sheet says so; if "Online speech recognition" is off it explains and opens the settings page), no tidy-up pass (no on-device model), no language picker (uses the Windows speech language), no live level waveform from the real engine |
| Morning briefing and wrap-up cards | Built | |
| Focus timer and Pomodoro, time spent per task | Built | |
| Habits (streaks, check-ins, history) | Built | |
| Insights, Momentum, Project Pulse | Built, unverified | Computed from the account's activity history like the Mac; reading that history from the real backend was never exercised |
| Goals editor and vacation mode | Built | Includes the review for goals edited on two devices (notice in the open editor, then Keep my goals / Use latest in editor), as on the Mac |
| Sync conflict review | Matches the Mac | The Mac no longer prompts for task, focus or template conflicts: it rebases and keeps the latest edit (`SyncAutoMerge`), as Windows does. The only review is the goals one above. Not built: the Mac backs up discarded work to Backups & restore first |

## Collaboration

| Feature | Status | Notes |
| --- | --- | --- |
| Share a project, invitations, roles, leave | Built, unverified | |
| Assignee on shared tasks | Built, unverified | |
| Shared comments with mentions; Mentions section | Built, unverified | |
| Files on tasks | Built, unverified | List, open, save a copy. Adding files is switched off, as it is on the Mac; no delete (the Mac has none) |
| Consistent copy: times, durations, priorities, sentence case | Built | Times follow the Windows short-time pattern (`TimeFormat`), durations are always "1h 30m", priorities "P1".."P3" on chips and "Priority 1".."No priority" in menus (`PriorityLabel`). UI text is sentence case; list names keep their capitals. Cut, Copy, Paste and Select all are not app commands (text boxes handle them natively), so the shortcuts sheet does not list them |
| Paste an image into a comment (thumbnail, preview) | Built, unverified | Same stored shape and 5 MB limit as the Mac; preview window with fit, zoom and Open in default app; also accepts a dropped image file and a copied image file. Clipboard and drop paths are covered by unit tests of the logic only |
| Audio comments | Built, unverified | Playback and recording on personal tasks; Windows audio code never run |
| Team projects: see, create, edit and delete tasks | Built, unverified | Only appear when the service enables teams for the account; it is off by default, so ordinary accounts see none on any device. Details in [TEAMS.md](TEAMS.md) |
| Teams: "Your teams…" (Settings > Account > Teams), team detail with folders, members, roles, invitations and ownership transfer; team project management; project adoption; team template library; shared workflow runs; move shared task, assignee recipients and shared labels | Built, unverified | Same hosted functions and bodies as the Mac, fakes only in tests and previews. Off by default on the service: when it answers that teams are unavailable the screens say "Teams aren’t available for this account yet.", not an error. Details in [TEAMS.md](TEAMS.md) |
| Team projects: complete and batch-edit shared tasks | Built (partly), unverified | Completing a shared task, batches of completions, planning edits and deletes are routed through the sync engine (TeamCompletion / TeamTaskBatch headers, one RPC each, acknowledgement, review state, team-aware Undo) with `TeamCompletionDraft`, the completion review sheet (single and group), the planning review and the selection review. Reminders, repeat, labels, assignee and move editors are in the inspector for shared tasks. Also built: "Assign shared tasks…", complete, delete, deadline and estimate batch commands in the Task menu, palette, row and board menus, a review for refused edit and delete selections, batch recovery drafts ("Keep edits as draft" in the group sheet), the multi-patch rule, the completion review bound to the live engine, and the inspector delete review. Not done: a list screen for batch drafts, "Unsent task edits". Saved team drafts are under Backups and restore. Adoption with provider files can be prepared and committed |

## Data

| Feature | Status | Notes |
| --- | --- | --- |
| Project templates (save, use, library, export/import, workflow starters) | Built | |
| Import from Todoist and TickTick | Built, unverified | Todoist import calls a backend function that was never invoked |
| Import from Things or Apple Reminders | No equivalent | |
| Backup, restore, encrypted recovery copies | Built | Round 5, data safety: quitting (tray Quit, Ctrl+Q, window close, Alt+F4, Windows shutdown or log-off) flushes every open editor (pop-up, expanded view, task windows), waits for signed-in writes in flight and keeps an unsent comment; the daily copy is on by default (as on the Mac) and a half-hourly timer makes the next one while the app stays open, with "Daily backup could not be saved" shown in Back up and restore; each recovery copy has "Export copy…"; typed-but-unsaved title, notes and comments are kept encrypted ("Unsent task edits": Add to Inbox, Export original, Discard) and an unsent comment returns when the task reopens; an unreadable workspace file is set aside whole, announced by a banner, and listed under "Preserved workspace files" with "Export original…". A saved filter that cannot be read shows "Filter unavailable" with the reason and "Edit filter…", and printing is refused. Not built: the Mac refuses to quit while an edit cannot be kept (Windows quits and relies on the kept copy), repair/reopen button (Windows already reopens from the last good copy), private audio and upload recovery |
| Print or export… review (paper, notes, checklists, page preview), CSV export | Built, unverified | Print goes through the browser (Ctrl+P there, or Save as PDF); the Mac draws its own PDF, so the page count is an estimate and there is no native Save PDF. Also saves a web page |
| Onboarding and starter project | Built | Welcome: left-aligned, Skip and Get started (Esc skips). Shared dialog frame (title, scrolling body, footer; Esc cancels, focus returns). Plan into the ring is Ctrl+Shift+P so Ctrl+P stays Print |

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
| Taskbar count badge | Differs, built, unverified | The Mac sets no Dock badge, so this is an extra and is **off by default** (Settings > Desktop). When on, `ITaskbarList3::SetOverlayIcon` shows today's open task count (the tray header's number, "99+" above 99). Plan and image unit tested/rendered off-screen; the overlay call itself never run |
| Widgets (the Mac's 12 widget kinds) | Built, unverified; needs signing | See [WIDGETS.md](WIDGETS.md). All 12 have card data (Core, unit tested) and an Adaptive Card template; a widget provider program and a sparse MSIX package are built by CI, **unsigned**. Not registered or seen on a real widgets board: that needs a signing certificate. Differs: the Focus session card shows when the session ends, not a live countdown; My list, Pinned note and Project pulse are picked from buttons on the card; Deadline radar, A small window and Day capacity use the Mac's defaults (7 days, 25 min, today) because the board has no per-widget options for them yet |
| Controls (Add Task, Open Today, Focus timer) | No equivalent | macOS Control Center controls; the Add task and Today buttons on the Today widget and the jump list cover them |

## Apple-only features with no Windows counterpart

Handoff, Spotlight indexing, reading the device calendar,
on-device AI features (including "Suggest steps"), a share target, and import from Things or Apple
Reminders.

## Known behavioural difference

Windows time zone data has no record of Samoa skipping 30 December 2011, so date arithmetic across that day in
`Pacific/Apia` differs from the Apple apps. Four test cases for it are skipped on Windows.

## Setting up Google and Outlook calendar sign-in

The owner steps (register the Google and Microsoft apps, supply the client IDs) are in the README section
"Setting up Google and Outlook calendar sign-in (owner steps)". In short: a Google **Desktop app** OAuth client
(Calendar API enabled, scopes `calendar.readonly` and `calendar.events`) and a Microsoft Entra registration (public
client, redirect `http://127.0.0.1`, delegated Graph `Calendars.Read`, `Calendars.ReadWrite`, `offline_access`), then
`TASKFOLD_GOOGLE_CLIENT_ID`/`TASKFOLD_GOOGLE_CLIENT_SECRET` and `TASKFOLD_MICROSOFT_CLIENT_ID` (or
`oauth-clients.json` in the app data folder). Without them the sign-in buttons stay disabled.

## Date words, habit menu item and Today chips

Done. Settings, Planning, Date words (Next week means, Weekend starts) now drive the task menu Schedule items, the detail date picker and typed "next week" / "this weekend" in quick entry (one Core helper, `PreferenceEdits.DateWordDay`; disabled while the stored row is unsupported, as on the Mac). The task menu has Track as habit / Stop tracking as habit. The Today header shows the "Habits 2/4" chip (opens Habits) and the "7-day streak" chip (opens Insights, as on the Mac), only when there is something to show.
| Keyboard and commands on the selection (round 5, area D) | Built | Indent / Outdent / Make it a task (Ctrl+] / Ctrl+[, Ctrl+Alt+Right / Left in the list) act on the selected row with no card open, and are in the row menu (dimmed when they cannot apply). Task-menu commands for the selection, also in the palette: Schedule today (Ctrl+T in the list; Ctrl+Alt+T is the Calendar's "Today in Calendar"), tomorrow (Ctrl+Alt+Shift+T), this weekend, next week, Remove date, Set priority 1-4 (no Ctrl+Alt+digit: those are the layouts; Ctrl+1-4 in the list), Move to project…; they act on the list selection (one or many), else on the task open in a card (Board card, Calendar chip), with the usual toast and Undo. The menu of several selected rows starts with "Edit N tasks…" (batch editor). Ctrl+Down / Ctrl+Up in a card follow the Board's cards (column by column) and the Calendar's dated tasks (day by day), as the Mac. Board and Calendar have no multi-selection, so commands there act on the open card's task |

## Round 5, area F: task details, composer, tray, focus, team dialogs

Done (self tests in `Preview/SelfTests/ParityFSelfTests.cs`, mode `parityf`, real headless mouse and keyboard).
- Attach a file to a personal task: "Attachment..." in the task's Add menu, "Attach file..." in the Attachments section, and dropping files on the task. Stored like the Mac: `attachments` entry with id, name, size, type, `data:` URL and `uploadedAt`, 5 MB cap ("Choose a file smaller than 5 MB."). Core `TaskFileAttachments`. Shared tasks keep the shared files panel. (The OS drop itself is not exercised headless; the picker and drop share `AttachFilesAsync`.)
- Reminder row shows a "Delivery off" badge (tooltip "Reminders are off on this PC. Turn on delivery in Settings > Reminders.") when reminders exist and Settings > Reminders is off; follows the setting live.
- Repeat editor has "Track as habit" (with "Shows streaks and a history in Habits. The task keeps repeating as usual.") for personal repeating tasks that are or could be habits.
- Composer more menu ("..." after the chips): Reminder, Deadline, Estimate, Repeat (Deadline and Estimate start at today / 30 minutes and open their picker, as on the Mac), with deadline, estimate and repeat chips whose x takes the value back. Not copied: the Mac hides Repeat once set; Windows keeps it as "Edit repeat".
- Brain dump from the composer: Ctrl+Shift+B in quick add and the inline card, and "Brain dump..." in the more menu. The composer closes (its draft is kept) and the Brain dump opens with the text and the project.
- Tray right-click menu has "Settings...".
- Focus sheet: searchable task chooser (title, project, section, notes; Core `FocusTaskCatalog`), and "Replace the current session?" before starting over a running timer. Starting focus on a task while a timer runs, and the new "Start another session..." link on the timer, open the sheet.
- The three dead close callbacks (saved team drafts, completion review, "Use shared workflow" from the template library) now close their dialogs.

## Planning and reminders wiring (round 5)

Done. Blocked tasks leave Today and Upcoming (View menu toggle, per device). The Automatic reminder (Settings, Reminders) is applied by the one task write path whenever a task gains a date and time: composer, When picker, row date popover, calendar drag, batch edit; a task with its own reminders, an earlier timed state or a "none" default is left alone, and undo returns both. The Focus-finished toast ("Time well spent") is scheduled with Windows for the end of a running session and withdrawn on pause, extension or finish (follows Task reminders). Today shows a "Set hours" capsule when no working hours exist (opens Settings, Planning); the ring menu does the same and now really receives the right-click. "Set a daily goal" on the Momentum card jumps to the goals editor. A project list shows its week ring ("0m of 4h 15m this week") under the title. Not ported: opening the reminders picker on a draft task (the Mac applies the default there; Windows writes immediately, so the default is already applied when the time is set).
