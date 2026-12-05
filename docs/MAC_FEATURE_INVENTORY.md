# Taskfold (macOS) feature inventory for a Windows port

Repo: /Users/davidbakposada/Downloads/TaskFold/TasskFold-MacOS (read-only research; `.worktrees/` ignored).
Paths below are relative to `Taskfold/` unless noted. Line numbers are as read in this session and may drift.

Tags: [PORTABLE] pure logic or backend contract, port as is. [APPLE-ONLY: framework] needs a rewrite. [WINDOWS-EQUIVALENT: ...] has a direct Windows counterpart.

Known doc/code drift to be aware of:
- docs/DESIGN_TOKENS.md says contentMaxWidth 860; code (Views/DesignTokens.swift) says 720. Use code.
- docs say screenTitle is 17pt Fraunces24pt-SemiBold; code also defines contentTitle 28, inspectorTitle 20, displayTitle 34, heroTitle 30, emptyTitle 22.
- README mentions a five-page welcome tour; code has SetUpYourDaySheet plus a welcome card and a starter project.
- README describes the inspector as a trailing column; current code (Dec 2026 decision) uses a 440pt popover anchored to the row, detachable to a floating window.
- Mac DESIGN_TOKENS.md (../DESIGN_TOKENS.md) adds tokens the in-repo copy lacks (heroTitle, emptyTitle, heroFigure, heroMeta, rowEstimate, selectionFill, hoverFill, chipFill, tooltip, tray, card, planTrayWidth, estimatePip, ringDropScale).

---

# 1. App shell

## 1.1 Window structure
- TaskfoldMacApp.swift (461 lines): `WindowGroup "Taskfold"`, min 820x520, default 1380x840, unified toolbar. Also `MenuBarExtra` (window style; content MenuBarContent, label MenuBarLabel) and a `Settings` scene. [WINDOWS-EQUIVALENT: WinUI 3 / WPF main window, tray icon with flyout, settings window]
- Preferences at launch: `appearance` (system/light/dark), `accent` (default "rose"). On launch starts GlobalQuickAddController, MenuBarClock (15 s tick), AgentRuntime.
- Views/RootView.swift (1167): signed in shows `WorkspaceView` (NavigationSplitView, prominentDetail); otherwise `AuthView`. Detail pane switches on section: Someday, Habits, Calendar, else TaskListView.
- Toolbar search field with scopes "This list" and "Everywhere" (RootView).
- Sheets: Finder (command palette), Plan day, Shut down, Brain dump, Live capture, Smart reschedule, Set up your day, Onboarding, Weekly review, Insights, Mentions, Project pulse, Focus, Pinned notes, Templates, Shared drafts, Archived projects, multi-line capture, import.
- Banners: FocusFilterBanner, AccessRecoveryBanner, SharedStorageSetupBanner.
- Sync: poll loop plus realtime socket gated by app activity (RootView).
- Quit is blocked while there are unsaved inspector edits or unpreserved audio recordings (TaskfoldMacApp).
- Panes: sidebar (min 200, ideal 230, max 320) | list pane (TaskListView or other section) | detail = popover (440 pt, NSPopover anchored to the row; ⌘O detaches to a floating window), multi-select = 360 pt BatchTaskEditor anchored to toolbar Details button. Optional day panel in Calendar when window >= 1240 wide.

## 1.2 Sidebar (Views/SidebarView.swift 355; Workspace.swift SidebarItem)
Order, top to bottom, with SF Symbol:
1. Inbox ("tray"). Count excludes someday-listed tasks.
2. Today ("sun.max"). Overdue count in a crimson capsule, then remaining.
3. Upcoming ("calendar.day.timeline.left")
4. Calendar ("calendar")
5. Someday ("moon")
6. Habits ("arrow.trianglehead.2.clockwise")
7. Mentions (only while unread mentions exist)
8. "Favorites" section ("star"), reorderable.
9. "Projects" section: expandable, hover "+", 8 pt ProjectPebble, nesting indent depth*12. Icon "folder.fill". Project context menu: Edit Project…, Add/Remove Favorite, Move Up/Down, Delete Project…. Header context menu: New Project…, Archived Projects….
10. "Filters" section (only when saved filters exist; starts collapsed; icon "line.3.horizontal.decrease.circle").
11. "Labels" section (only when labels exist; open by default if 5 or fewer; icon "number" in list, "tag.fill" in SidebarItem; always-visible chevron).
12. "Browse" section: "All tasks" ("tray.full"), "Assigned to me" ("person.crop.circle.badge.checkmark", only with shared work), "Completed" ("checkmark.circle").
- Foot: signed in = account chip (22 pt avatar, sync-issue dot) plus "⋯" tools menu; local mode = "On this Mac" row with "Sign In…" link (⇧⌘L).
- Tools menu items (icon): Mentions ("at"), Weekly review ("checklist"), Insights ("chart.xyaxis.line"), Templates ("square.stack.3d.up"), Shared drafts ("square.and.arrow.down"), Pinned notes ("pin"), Project pulse ("chart.bar"), Archived projects ("archivebox").
- Account menu: Sign In…, Account…, Import…, Invitations…, Settings….
- Drop targets: Today, tomorrow (via Upcoming), Inbox, any project.
- AppStorage: mac.sidebar.projectsExpanded, filtersExpanded, labelsChoice, browseExpanded.
- [PORTABLE] structure; icons [WINDOWS-EQUIVALENT: Segoe Fluent Icons / Fluent System Icons]. Drag and drop [WINDOWS-EQUIVALENT: WinUI/WPF drag drop].
- Workspace.swift: SidebarItem cases today, inbox, upcoming, calendar, all, assigned, someday, habits, completed, project, label, saved. Tool enum: mentions, weeklyReview, insights, templates, sharedDrafts, archivedProjects, multipleTasks, pinnedNotes, projectPulse, focus. CalendarMode: day, threeDay, fiveDay, week, month, year. SettingsTab: general, reminders, appearance, agents, account, privacy.
- Layout availability (Core/LayoutGrid.swift): TaskLayout list ("list.bullet"), board ("rectangle.split.3x1"), calendar ("calendar"). project and upcoming: list/board/calendar; today, label, inbox, saved: list/board; all and completed: list only. Placement keys `group:<projectID>:<sectionID|none>` and `scope:<preferenceKey>`.

## 1.3 List pane and toolbar (Views/TaskListView.swift 1623)
- ListToolbar (list sections only): "View" menu (icon "line.3.horizontal.decrease"), search, "New Task" capsule (icon "plus"; round "+" under 700 pt width; tooltip "New task (⌘N)"), Details toggle ("info.circle", badge in multi-select).
- View menu: Review Inbox… (Inbox), Plan Your Day… (Today), Review This Week… (Upcoming), Print or Export…, Recent Shared Task Moves, Add/Remove Favorite, Edit Filter…, Make Default View / Default View ✓, Filter submenu (Show Completed, Show Blocked Tasks on Today/Upcoming, Priority All/1-4), Sort (Default Order, Due Date, Title, Deadline, Estimate), Layout picker, Project: Edit Project…, Save as Template…, Sections…, Collaborators….
- Row context menu: New Task, Edit, Edit N Tasks…, Reschedule (Today "sun.max", Tomorrow "sunrise", This Weekend "beach.umbrella", Next Week "calendar.badge.clock", Pick a Date…, Remove Date), This Evening ("moon.fill"), Back to Today, Move to Someday ("moon.zzz"), Edit Deadlines… ("flag.checkered"), Edit Estimates… ("hourglass"), Assign Shared Tasks…, Edit Shared Labels…, Move to, Priority, Duplicate, Save as Template…, Copy Title, Delete.
- Keyboard: arrows move selection, Space completes, Return edits, Esc clears selection, Backspace deletes. Multi-select, drag and drop (sidebar items, calendar days, day headers).
- Undo strip at the foot: "Completed “…” · Undo ⌘Z".
- Priority-band ordering with a "Stays with P2" hint. Quick-entry chips are declinable (✕, Space or Delete on a focused chip).
- Row engine: Views/AppKitTaskList + AppKitTaskRow (NSTableView), key `mac.taskListEngine` default appkit; SwiftUI fallback TaskRowView. [APPLE-ONLY: AppKit NSTableView] -> [WINDOWS-EQUIVALENT: virtualized ListView/ItemsRepeater]
- Defaults: `defaultView`, `showBlockedTasks.today`, `showBlockedTasks.upcoming`, `mac.view.*`.

## 1.4 Task detail (Views/TaskDetailPopover.swift 682, TaskInspector.swift 1497)
- Opens by double-click, Return, ⌘E or Details button. ⌘↓ / ⌘↑ next/previous task; ⌘O detach. Autosave 0.6 s debounce (team tasks commit on blur). [APPLE-ONLY: NSPopover] -> [WINDOWS-EQUIVALENT: Flyout / TeachingTip / separate window]
- Fields (chips that reveal when unset): Date ("calendar"), Priority ("flag"), Labels ("tag"), Reminder ("bell"), Deadline ("flag.checkered"), Estimate ("hourglass"), Repeat ("repeat"), Assignee ("person.crop.circle.badge.plus"), Subtask ("list.bullet"), Blocker ("lock"), Waiting on, Attachment… ("paperclip"), Comment ("text.bubble").
- Also: task type picker (Task or Heading), toggle "Show notes in widgets", "Format notes…", "Suggest steps" ("sparkles"), "Shared conversation", "Audio comments", Indent, Outdent, "Make it a Task", Duplicate, "Move shared task…", "Delete Task…".
- Recurrence editor: toggle "Repeat task", "Track as habit", Frequency (Daily, Weekly, Monthly, Yearly, Custom days), "Repeat from completion", "Use completion calendar day", monthly "Repeat on" (Day of month, Multiple dates, Weekday of month), month picker, "End date", "Limit occurrences", "Upcoming occurrences".
- BulkDeadlineEditor: "Set a deadline" or "Clear deadlines".

## 1.5 Menu bar commands (TaskfoldMacApp.swift:243 TaskfoldCommands)
File / app:
- New Task ⌘N; New Project… ⇧⌘N; New Filter…; New Label…; New Section… ⌥⌘N (project only); Import…; Add Multiple Tasks…; Brain Dump… ⌥⌘B; Print or Export… ⌘P (on Today ⌘P is "Plan Into the Ring"/"Done Planning").
Edit:
- Undo ⌘Z; Redo ⇧⌘Z; Search Everywhere… ⌘F; Find Commands… ⌘K; Search This List ⇧⌘F.
Task:
- Complete/Reopen Task(s) ⇧⌘K; Edit Task ⌘E; Indent Task ⌘]; Outdent Task ⌘[; Make it a Task; Reschedule submenu (Today ⌥⌘T, Tomorrow ⇧⌥⌘T, This Weekend, Next Week, Remove Date); Edit Deadlines… ⌥⇧⌘D; Assign Shared Tasks…; Edit Shared Labels…; Edit Estimates…; Move to Project submenu; Priority submenu (Priority 1-3 and None, ⌥⌘1...4; while editing a note becomes "Text style" with ⌥⌘0-n); Duplicate ⌘D; Start Focus Session… ⌥⌘F; Delete ⌘⌫.
View:
- Today ⌘1, Inbox ⌘2, Upcoming ⌘3, Calendar ⌘4, All Tasks ⌘5; Show/Hide Details ⌥⌘I; Show/Hide Day Panel; Days in Calendar (3 Days, 5 Days, "7 Days (Week)"); List/Board/Calendar Layout ⌃⌘1/2/3; Plan Into the Ring / Done Planning ⌘P (Today); Plan Your Day… ⌥⌘P; Schedule My Day ⌥⌘S; Review This Week… ⌥⌘W; Reschedule Overdue Smartly…; Shut Down Day… ⌥⌘E; Sync Now ⌘R; Today in Calendar ⌘T; ← / → previous/next period.
Window menu additions: Pinned Notes, Mentions, Weekly Review, Insights, Project Pulse, Templates, Shared Drafts, Archived Projects.
Account menu: Manage Account…, Sign In… ⇧⌘L (local mode only), Import…, Invitations….
Help: Show Starter Project, Taskfold Help (opens GitHub repo).
Notifications: UNUserNotificationCenter delegate; reminder category actions Complete, Remind me in 1 hour (snooze minutes setting), Move to tomorrow; focus-finish category. [APPLE-ONLY: UserNotifications] -> [WINDOWS-EQUIVALENT: toast notifications with buttons (AppNotificationBuilder), COM activator]
Mac ⌘ maps to Ctrl, ⌥ to Alt, ⌃ to Ctrl+Win or a different chord on Windows.

## 1.6 Settings (Views/SettingsView.swift 732; window 620 wide, 240-720 tall; tab strip)
Tabs in order: General ("gearshape"), Reminders ("bell"), Appearance ("paintpalette"), Agents ("powerplug"), Account ("person.crop.circle", pending-invitation badge), Privacy ("hand.raised").
- General: Start view picker (Today, Inbox, Upcoming, All, Completed, Calendar, projects, labels); "Play sound on completion" (`playCompletionSound` default true); Quick Add: "Quick Add from anywhere" shortcut recorder (default ⌃⌥Space), "Clear", "Reset to ⌃⌥Space"; "Show in menu bar" (`showInMenuBar` true); "Show current task in menu bar" (`showMenuBarTitle` false); "Open at login" [APPLE-ONLY: ServiceManagement SMAppService] -> [WINDOWS-EQUIVALENT: Startup task / Run registry key]; "Date words" (next-week day and weekend day; signed in only; PlannerSettings.swift DatePhrasePreferencesView); MacSwipeSettings (row gestures; RowSwipe.swift 296; keys `mac.rowGesture.leading|trailing|fullSwipe`); "Show Starter Project" button.
- Reminders: toggle "Task reminders", status text, system-settings button; sections "Automatic reminders", "Snooze", "Place reminders" (places live on iPhone), "Remote reminders".
- Appearance: System / Light / Dark; Density Compact / Roomy (`mac.taskDensity`); toggle "Day ring" (`showDayRing`); Accent: 8 swatches plus custom colour wheel plus "Recent" (up to 24, `mac.savedAccents`); "Show time blocks in Calendar" (`calendarBlocks.enabled`, CalendarBlocksViews).
- Agents (AgentsSettings.swift 513): "Let AI agents use Taskfold on this Mac" (default off); "Ask me before an agent changes more than [10] tasks"; "Show 'added by' on tasks for [24 hours]"; "Activity log · Keep [30] days"; connection kinds Claude Desktop, Claude Code, Other MCP app.
- Account: signed out "Not signed in", "Create Account…", "Sign In…"; signed in "Signed in as", avatar with "Change Photo…" and "Remove Photo", "Display name" with "Save Profile"; Security: "Change Email…", "Change Password…", "Send Password Reset Email", "Delete Account…" (AccountSecurityViews.swift 120, AccountRemoval.swift 337); Import: "Import…" (Todoist, Things, TickTick, Reminders); "Project invitations…"; "Email to Taskfold…"; "Task connections…"; "Your teams…"; "Automation access…"; Data: Storage, Pending changes, Last sync, "Sync Now"; BackupTools; "Sign Out…" (or "Close Local Workspace…").
- Privacy: PrivacyFacts items and controls (export, local, delete).
- Debug-only: capture and notification inspection panes.
- AppearanceSettings.swift (98), PlannerSettings.swift (223; working hours, calendars), HolidayCalendarReview.swift.

## 1.7 Menu bar extra and global quick add (GlobalQuickAdd/)
- GlobalQuickAdd.swift 310: floating NSPanel (non-activating, floating level, all Spaces), 560 wide, material background, top third of screen where mouse is. Shows TaskCapturePanel with Inbox default. Draft retained 10 minutes. ⌘+Return keeps open after add. Confirmation "Added to …". [APPLE-ONLY: NSPanel] -> [WINDOWS-EQUIVALENT: topmost borderless window, WS_EX_NOACTIVATE]
- GlobalHotKey.swift 69: Carbon RegisterEventHotKey; needs modifier ⌃/⌥/⌘ or an F-key. [APPLE-ONLY: Carbon] -> [WINDOWS-EQUIVALENT: RegisterHotKey]
- QuickAddShortcut.swift 122: reserved chords rejected: ⌘Space, ⌥⌘Space, ⌃Space, ⌃⌥⌘D, ⌘Tab, ⌘Q. Stored `quickAddShortcut` {keyCode, modifiers} or {cleared:true}. Windows reserved chords differ (Win+Space, Alt+Tab, etc.).
- MenuBarContent.swift 355: icon "checkmark.circle"; optional title like "▸ Write report · 18m" (NowNext); header "Today" with count badge; NowNext card with Complete ("checkmark"), Open Focus / Focus ("timer"), Tomorrow ("sunrise"); parser-backed add field; today and overdue tasks (limit 8, then "N more") with checkboxes; empty states "All clear for today" and "You did it"; footer "Open Taskfold", hint "⌃⌥Space to add from anywhere", "⋯" menu with "Settings…" and "Quit Taskfold". [APPLE-ONLY: MenuBarExtra] -> [WINDOWS-EQUIVALENT: notification-area icon + flyout]
- TaskCapturePanel.swift 575: prompt "New task — try “Call Sam tomorrow 3pm p1”"; 17 pt title field, property chips, declinable chips, warnings, footer with destination and "Add Task", microphone for live voice capture.

## 1.8 Onboarding (Views/OnboardingView.swift 228; Core/Onboarding.swift 234; OnboardingStore)
- SetUpYourDaySheet "Set up your day": working-hours start/end, start-view picker (Today, Inbox, Upcoming), Skip, Continue.
- Welcome card "Welcome to Taskfold": "Show me", "I know my way around".
- Starter project "Get to know Taskfold" colour #3b82f6, six deterministic UUIDv5 tasks (add-task, reschedule, subtask, working-hours, calendar, other-device) that tick themselves; pill "N of 6". Flag in `profiles.preferences.onboarding.starter`. Help > Show Starter Project restores. [PORTABLE]

## 1.9 Sign in and sign up (Views/AuthView.swift 602)
- Full page: 320 pt brand panel ("Taskfold", "A little clarity for your day.") plus 300 pt form; 440 pt sheet SignInSheet.
- Controls: "Continue with Google" (PKCE via ASWebAuthenticationSession, callback `taskfold://auth/callback`) [APPLE-ONLY: AuthenticationServices] -> [WINDOWS-EQUIVALENT: WebAuthenticationBroker or system browser PKCE + `taskfold://` protocol activation]; "or"; "Name (optional)"; "Email address"; "Password"; "Forgot password?"; "New to Taskfold?" / "Create account"; "Already have an account?" / "Sign in"; password-rules caption.
- Reset and email confirmation use a 6-digit emailed code ("Enter your email and we'll send you a 6-digit code…").
- "Use Taskfold without an account" (local mode; "Tasks stay on this Mac. You can sign in later."). Privacy line "Your data is described in Privacy."
- Local to cloud alert "Bring your tasks over?" buttons "Bring them over" / "Keep them separate". Local mode keys `localMode`, `localModeRepair.v1`.
- Backend: Supabase auth (shared with iOS and web). Core/Backend.swift 1971, Core/Identity.swift. [PORTABLE]

---

# 2. Numbered feature list

Format: N. Name. Behaviour. Core: ... Views: ... Tag.

## A. Capture and natural-language parsing
1. Quick entry parser. One-line text to task fields; groups: priority, labels, due_time, recurrence, due_date, deadline_date, duration_minutes, project_id, section_id, assigned_to, reminder_specs, planning. Core: Models.swift:1073 QuickEntry, :1400 QuickEntryContext, :1471 QuickEntryReferences. Views: TaskCapturePanel.swift, TaskListView composer. [PORTABLE]
2. Priority tokens. `p1`-`p4` or `priority 1`-`priority 4` (regex `\b(?:p|priority\s*)([1-4])\b`). [PORTABLE]
3. References. `#Project` (known projects), `#project:"Name"`, `/Section` (inside selected project), `+Person` or `+me`, `@label`, `%label`, `#label` (unknown hash falls back to a label). Names with spaces need quotes; leading backslash escapes; quoted text, URLs, emails and file paths stay literal; ambiguous or unavailable references stay in the title with a warning. [PORTABLE]
4. Estimate. `~25m`, `~2h`, `~90 min` (min, minute(s), m, hour(s), hr(s), h; up to 10080 min). Core: Models.swift duration_minutes. [PORTABLE]
5. Deadline. `{2026-10-09}` or `{tomorrow}`; independent of planned date. [PORTABLE]
6. Dates. today, tomorrow, yesterday; weekdays full or 3-letter with optional "next "; `YYYY-MM-DD`; "Month D[st|nd|rd|th][, YYYY]"; "D Month [YYYY]"; next week/weekend/month/year; this weekend; end of month/year; "in N day/week/month/hour/minute"; compound offsets "N days/weeks before|after <date>" chainable up to 4 times within 3650 days ("one" accepted for 1). "next week" and weekend use preferences (nextWeek default Monday = index 2, weekend default Saturday = 7). Core: Models.swift, Planner.swift. Tests: NaturalDateTests. [PORTABLE]
7. Times. noon, midnight, morning (09:00), afternoon (12:00), evening (19:00), night (22:00); `14:00`, `2:30pm`, `2pm`, `at 5`, `in the morning`. Time without date = today, or tomorrow if passed. [PORTABLE]
8. Recurrence phrases. daily/weekly/monthly/yearly; "every day/week/month/year"; "every N days|weeks|months|years"; "every other …"; "every weekday(s)/workday(s)/weekend(s)"; "every mon,wed,fri" (also "and"); "every first|second|third|fourth|fifth|last <weekday>"; "every month on the 15th"; "every month on 1st, 15th"; "every year on March 3"; `every!` = repeat from completion; suffixes "starting|from <date>", "until|ending <date>", "for N times|occurrences" (1-999); interval 1-365. Core: Recurrence.swift (435), Models.swift. [PORTABLE]
9. Reminder tokens. `!30m`, `!2h`, `!1d` (from now); `!30mb` / `!30m before` (before plan; "after" or "a" accepted); `!tomorrow 9am`, `!mon 9:00`, `!2026-10-09 14:00`, `!9am`; `!later` (+4 h); `!every sat 9am` (independent calendar schedule). Max 20 specs per task, future times only. Core: Models.swift:2852 QuickReminderText. [PORTABLE]
10. Planning words. "this evening" and "someday" where the surface can file them. Core: Planning.swift. [PORTABLE]
11. Places. "at Home", "arrive at Home", "leave Home" (saved place; kept in memory only). Core: LocationReminders.swift. Logic [PORTABLE]; geofencing [APPLE-ONLY: CoreLocation] -> [WINDOWS-EQUIVALENT: Windows.Devices.Geolocation geofences]
12. Declinable chips and warnings. Chips show what was parsed; dismissing keeps the text literal. Core: QuickEntry. Views: TaskCapturePanel, composer. [PORTABLE]
13. Quick-add completion popovers for #, /, +, @ references. Core: QuickEntryReferences. Tests: QuickReferenceCompletionTests, QuickPlanningCompletionTests, QuickCompletionBoundsTests. [PORTABLE]
14. Multi-line capture "Add Multiple Tasks…". One task per line, indentation to subtasks, one undo group. Core: ProjectWorkflows.swift MultiLineCapture. Views: WorkflowViews.swift MultiLineCaptureView. [PORTABLE]
15. Global quick add (see 1.7). Views: GlobalQuickAdd. [WINDOWS-EQUIVALENT: RegisterHotKey + topmost window]
16. Voice capture ("Talk it out"). Speech to draft then parser. Core: VoiceDraft, LiveCapture, LiveSpeech. Tests: VoiceDraftTests, LiveCaptureTests. [APPLE-ONLY: Speech/AVFoundation] -> [WINDOWS-EQUIVALENT: Windows.Media.SpeechRecognition / Azure Speech]
17. Brain dump (⌥⌘B). Paragraph to phrases (on-device model or deterministic rules), each through QuickEntry; "Add N tasks" is one undo group. Core: BrainDump.swift 244. Views: BrainDumpView.swift 380. Deterministic path [PORTABLE]; model [APPLE-ONLY: FoundationModels]
18. Share extension capture "Save to Taskfold" (Title, Notes, Source link) into private drafts reviewed in "Shared drafts". Core: SharedCapture*. Views: TaskfoldShare/ShareViewController.swift 119. [APPLE-ONLY: Share extension + App Group] -> [WINDOWS-EQUIVALENT: Windows share target (package ShareTarget) / protocol handler]
19. Email capture. Per-address alias (domain plus 32-byte random local part), optional project; "Email to Taskfold…". Core: EmailCapture.swift 257. Views: EmailCaptureView.swift 275. [PORTABLE] (address in OS credential store)

## B. Task fields
20. Task model. Columns: id, user_id, title, description, completed, priority (1-4, default 4), due_date, due_time, project_id, section_id, labels, subtasks, reminders, attachments, comments, created_at, completed_at, assigned_to, scheduled_at, completion_version, task_generation, is_heading, waiting_on, parent_id, child_order, is_recurring, recurrence_pattern, recurrence_end_date, recurrence_parent_id, deadline_date, duration_minutes, reminder_specs, time_zone, source_metadata. Core: Models.swift (3410). [PORTABLE]
21. Priority. P1-P4 with check ring strength: P1 2.5 pt crimson 15/18% fill; P2 crimson 60% 2 pt; P3 ink 40/45% 1.5 pt; P4 ink 25/28% 1 pt. Views: TaskRowView, DesignTokens. [PORTABLE]
22. Planned date and time (due_date/due_time), deadline (deadline_date, separate), estimate (duration_minutes), notes (description; rich NoteMarkup), links rendered as page titles (Links.swift 386, LinkPresentation titles cached under `linkTitles`; [APPLE-ONLY: LinkPresentation] -> [WINDOWS-EQUIVALENT: HttpClient title fetch]).
23. Notes formatting. Paragraph styles (⌥⌘0-n), lists, pinned notes. Core: NoteMarkup.swift 338, NoteFormatting*. Tests: NoteMarkupTests, NoteListFormattingTests. [PORTABLE] (editor [WINDOWS-EQUIVALENT: RichEditBox])
24. Completion. TaskCompletion (Models.swift:2499) handles recurring rollover, completion_version, undo. Tests: TaskCompletionTests, CompletionRevisionTests. Completion sounds complete.wav and complete-ring.wav at 0.5 volume. [PORTABLE]
25. Heading rows (is_heading, "Make it a Task"). Tests: TaskKindTests, HeadingPortabilityTests. [PORTABLE]
26. Dependencies and "Waiting on". Blockers ("lock") hide blocked tasks on Today/Upcoming unless "Show Blocked Tasks". Core: TaskDependencies.swift 201. [PORTABLE]
27. Attachments and files. Core: TaskFileUpload.swift 202. Views: TaskFileUploadView 543 ("Shared files…"). [PORTABLE]; Quick Look [APPLE-ONLY: QuickLook] -> [WINDOWS-EQUIVALENT: shell preview handlers]
28. Duplicate, move, copy title, delete with undo (Core/Models.swift EditHistory :1572; Store.swift 7315). [PORTABLE]
29. Row swipe gestures (MacSwipeSettings, RowSwipe.swift). [WINDOWS-EQUIVALENT: SwipeControl / pointer gestures]
30. Haptics (NSHapticFeedback: tick, drop, complete, celebrate). [APPLE-ONLY: NSHapticFeedback] -> [WINDOWS-EQUIVALENT: none; sound only]

## C. Subtasks
31. Subtask tree. parent_id/child_order, indent ⌘] / outdent ⌘[, collapse, progress. Core: TaskTree.swift 700. Tests: TaskTreeTests, ChildRowSatellitesTests, LegacySubtaskConversionTests. [PORTABLE]
32. Suggest steps. On-device breakdown into subtasks. Core: TaskBreakdown. Tests: TaskBreakdownTests. [APPLE-ONLY: FoundationModels] -> [WINDOWS-EQUIVALENT: Windows Copilot Runtime / Phi Silica]

## D. Projects, sections, labels
33. Projects with colour (8-colour palette, OKLCh nearest-hue mapping, FNV-1a fallback), nesting, favorites, archive, edit, delete. Core: Brand.swift, ProjectWorkflows.swift, Collaboration.swift. Views: SidebarView, Editors.swift, WorkflowViews.swift (ArchivedProjectsView). [PORTABLE]
34. Sections within a project ("New Section…" ⌥⌘N, "Sections…"). Collapsed state `mac.collapsedProjectSections`. [PORTABLE]
35. Labels (`@`/`%`), shared labels ("Edit Shared Labels…"), sidebar Labels group. [PORTABLE]
36. Favorites and reorder (sidebar). [PORTABLE]
37. Project colours map Todoist names via namedColours (Brand.swift). [PORTABLE]
38. Project templates and workflows (see section K).

## E. Views
39. Today. Hero header (Fraunces 30), day ring, overdue + today, "A clear day." empty state, "This Evening" group, briefing cards, streak and habits chips. Core: Planner.swift, Planning.swift, Momentum.swift, Briefing. Views: ListTitleHeader, TodayRing 639, DayRingPlanning 467, BriefingCards, MomentumViews, CraftMomentsViews. [PORTABLE]; ring drawing [WINDOWS-EQUIVALENT: Win2D/Skia]
40. Inbox with count excluding someday items; Inbox review (see 55).
41. Upcoming (day groups; layouts list, board, calendar). Core: TaskDayGroups. [PORTABLE]
42. Calendar. Modes Day, 3-day, 5-day, week, month, year; day panel at >= 1240 wide; Today ⌘T; ← →. Views: CalendarView 817, HourlyPlanner 1057, TimeGrid 144, LayoutViews 271 (MonthCalendarView), ScheduleProposalViews 527. Context menu on blocks: Open in Inbox... (Open in Inspector), Complete/Reopen, Delete. Drag tasks onto days. [PORTABLE]
43. Someday and Habits as sections (reserved view_orders rows). [PORTABLE]
44. All Tasks and Completed (list only). [PORTABLE]
45. Assigned to me (shared work). [PORTABLE]
46. Board layout (columns by section/day/priority) and calendar layout. Core: LayoutGrid.swift. Tests: LayoutGridTests. [PORTABLE]
47. Sort (Default, Due Date, Title, Deadline, Estimate), group (project, priority, deadline), default view (`defaultView`), per-view prefs `mac.view.*`. [PORTABLE]
48. Reserved rows in `view_orders` store Someday, This Evening, day plan, habits, weekly review, pinned notes (JSON keys `planning:*`, `weekly:review`, `planning:habits`). [PORTABLE]

## F. Filters
49. Filter language (Core/Filters.swift 1265, FilterParser at :877). Tokens: whitespace, quoted strings (backslash escape), punctuation `( ) & | ! ,`. Precedence OR (`or`, `|`) < AND (`and`, `&`) < NOT (`not`, `!`) < atoms. Comma separates up to 20 sections (top level only). Limits: 4000 chars, 300 tokens, depth 24. [PORTABLE]
50. Atoms. `#Project`, `##Project` (tree incl. subprojects), `#Inbox`, `#name*` wildcard; `@label`, `%label`, `@name*`; `/section*`; bare words all, inbox, today, overdue, recurring, assigned, root, subtask, parent, shared, personal; `no date|deadline|estimate|time|labels|priority`; `priority N` / `p1`-`p4` / `priority=N`; `planned today|overdue`; `N days` / `-N days` (1-3650); `next N days`; `completed`; `open`; `duration<=N`; `search:text`; `project:`, `project-tree:`, `section:`, `label:`, `assignee:`, `assigned to:`, `assigned-by:`, `assigned by:`; `due:`, `before:`; `deadline:` (today, overdue, `nextN`, date, phrase), `deadline-before:`; `date:`, `date before:`, `date after:` (planned), `effective-due …`, `deadline on|before|after`; `created:`, `created before|after`; `time:`, `time before|after`; `… matching:` patterns with `*` and backslash escape. Colon optional for known prefixes. Date references: "in N days", "N days ago", phrases, "<day> at HH:MM"; elapsed windows "now", "+N minutes|hours", "-N …" (1-10080 min). [PORTABLE]
51. Stored as JSON `{version:1, root:{op,...}}`; ops predicate, and, or, not, sections. Predicate fields at Filters.swift:693-752. [PORTABLE]
52. Saved filters ("New Filter…", "Edit Filter…"), builder and board editor (SavedViews.swift 617). [PORTABLE]
53. Filter assistance. Natural language to filter. Core: FilterAssistance.swift 470. Views: FilterAssistanceView. Deterministic [PORTABLE]; model [APPLE-ONLY: FoundationModels]
54. Local filter descriptions and review summary. Tests: LocalFilterDescriptionTests, FilterReviewSummaryTests. [PORTABLE]
Also "Search This List" ⇧⌘F filters in place.

## G. Planning, day plan, weekly review, brain dump, inbox review
55. Inbox review. Batches of 5, 10 or all; decisions kept, moved, completed. Core: InboxReview.swift 63. Views: InboxReviewView 225. Tests: InboxReviewTests. [PORTABLE]
56. Plan Your Day (⌥⌘P). Steps Triage, Estimate, Time-block, Done; keys T, M, D, Space, →; skip reasons "Needs an estimate", "Longer than any free gap", "No room left today", "No working hours today", "Kept for this evening"; reserved keys `planning:day:<date>`. Core: DayPlan.swift 919. Views: DayPlanViews 1121, PlanDayView 382. Tests: DayPlanTests. [PORTABLE]
57. Shut Down Day… (⌥⌘E). Evening ritual; key `planning:shutdown:<date>`. [PORTABLE]
58. Schedule My Day (⌥⌘S). Ghost proposal blocks with dashed borders at 25% opacity. Core: Planner.swift 751. Views: ScheduleProposalViews. Tests: SchedulePlanTests. [PORTABLE]
59. Smart reschedule of overdue. Spreads over next working days by priority, nearest deadline, oldest date; earliest day with room, never after deadline; no estimate = 30 min; recurring moves to next occurrence; optional model note per day; one undo group. Core: SmartReschedule.swift 368. Views: SmartRescheduleView 387. Tests: SmartRescheduleTests. [PORTABLE]; note [APPLE-ONLY: FoundationModels]
60. Weekly Review (⌥⌘W). Steps Inbox ("tray"), Slipped last week ("arrow.uturn.forward"), Estimates ("timer"), Next actions ("folder"), Someday ("moon.zzz"), Next week ("calendar"); key `weekly:review`; reminder keys `weeklyReviewReminder`, `weeklyReviewReminderWeekday`, `weeklyReviewReminderMinutes`. Core: WeeklyReview.swift 340. Views: WeeklyReviewView 630. Tests: WeeklyReviewTests. [PORTABLE]
61. Day ring. 72 pt, segment per task by estimate and project colour; open 6, done 10, gap 2, remainder 1. "Plan Into the Ring" (⌘P on Today) with a 290 pt PlanTray and drag to plan; "Fix it…" when overbooked; header "4h 30m of 7h 30m", "3h free · 1h 30m done". Core: DayRing logic; Views: TodayRing 639, DayRingPlanning 467. Tests: TodayRingTests, DayRingHeroTests. [PORTABLE]
62. This Evening and Someday placements. Core: Planning.swift 272, DayPlacement (Models.swift:2130). Keys `planning:someday`, `planning:evening:<day>`. Tests: EveningSomedayTests. [PORTABLE]
63. Momentum and calm score. Levels Starting 0, Steady 50, Focused 250, Flowing 1000, Unstoppable 2500, Luminous 5000; calm 0-100; daily and weekly streaks; vacation mode; celebration `lastGoalCelebration.`. Core: Momentum.swift 406. Tests: MomentumTests, CraftMomentsTests. [PORTABLE]
64. Briefing cards (morning, wrap-up). Tests: BriefingTests. [PORTABLE]
65. Insights and Project Pulse, productivity goals editor. Views: ProjectPulseView 607 (InsightsView, ProductivityGoalsEditor). Tests: ProjectPulseWidgetTests, ProductivityWidgetTests. [PORTABLE]
66. Working hours and capacity. Core: Planner.swift (WorkingHours, PlannerEvent, capacity, TaskPlanner.dayKey/fields, TaskDeadlines). Tests: PlannerTests. [PORTABLE]

## H. Habits
67. Habits. Tracked recurring-task roots (`planning:habits`); day states untracked, notScheduled, pending, done, missed; vacation freezes streaks; 12-week heatmap; 7-dot row per card. Core: Habits.swift 425. Views: HabitViews 390, HabitsView 121. Tests: HabitsTests. [PORTABLE]

## I. Focus, pomodoro, actual time
68. Focus session. Durable UTC-ms clock; running/paused/stopped; 1-180 min; synced `focus_sessions` row with 8 fixed keys; ⌥⌘F. Core: FocusSession.swift 268. Views: FocusSessionView 371. Tests: FocusSessionTests, FocusWidgetTests. [PORTABLE]
69. Pomodoro. Work 25 (1-180), short 5 (1-60), long 15 (1-120), rounds 4 (2-8), autoStart off; keys `pomodoro.work|short|long|rounds|auto|mode`; device-local tally. Core: Pomodoro.swift 323. Views: PomodoroViews 204. Tests: PomodoroTests. [PORTABLE]
70. NowNext (running focus, else next timed block, else next due task). Core: NowNext.swift 98. [PORTABLE]
71. Actual time tracking ("actual:" prefix rows). Core: ActualTime. Tests: ActualTimeTests. [PORTABLE]
72. macOS Focus filter limiting projects (banner "Focus: Work · showing 3 projects"). Core: FocusFilter.swift. [APPLE-ONLY: Focus filters/AppIntents] -> [WINDOWS-EQUIVALENT: Focus assist / presence status check]

## J. Reminders
73. Reminder specs (Core/Reminders.swift 1306). Absolute; relative to plan (before/after); version 2 independent calendar schedules; version 3 local elapsed-interval schedules; versions 6 and 7 location references; max 20; time zones; per-task opt-out. Tests: ReminderTests, ReminderDeviceTests, ReminderIntervalScheduleTests, IntervalReminderTests, ReminderPresentationTests, ReminderTravelTests, TimeSnoozeTests. [PORTABLE]
74. Local delivery with actions Complete / Remind me in 1 hour / Move to tomorrow; admission rules. Tests: NotificationAdmissionTests. [APPLE-ONLY: UserNotifications] -> [WINDOWS-EQUIVALENT: toast with buttons, scheduled toasts]
75. Automatic reminders and snooze (`taskfold.snooze.minutes.*`, `remindersEnabled`). Views: ReminderEditor 691, ReminderAutomaticPreferencesView, ReminderSnoozePreferencesView. [PORTABLE]
76. Holiday-skipping policies (HolidayCalendar.swift 628; `taskfold.holidays.defaultCountry|defaultCountryName|defaultMode|avoidWeekends`; reviewed iCalendar file or public service). Tests: HolidayCalendarTests. [PORTABLE]
77. Location reminders (arrive/leave, one-shot or every visit, private places; places live on iPhone). Core: LocationReminders.swift 1511. Views: LocationPlaceStore. Tests: LocationReminderTests, LocationRepeatTests, LocationPlaceStoreTests. [APPLE-ONLY: CoreLocation] -> [WINDOWS-EQUIVALENT: Geolocator geofences]
78. Remote (push) reminders (APNs; not enabled). [APPLE-ONLY: APNs] -> [WINDOWS-EQUIVALENT: WNS]
79. Weekly-review reminder and deadline notifications. [PORTABLE] + toast.

## K. Calendar integrations
80. Read calendar busy time. Core: CalendarEvents.swift 185. [APPLE-ONLY: EventKit] -> [WINDOWS-EQUIVALENT: Microsoft Graph / Windows Appointments API / CalDAV]
81. Cloud calendars OAuth read-only (Google and others). Core: CloudCalendars.swift 455 (credentials in secure store under `<bundle>.calendar.oauth`). Tests: CloudCalendarTests. [PORTABLE] + [WINDOWS-EQUIVALENT: Credential Locker]
82. Write time blocks to Calendar. Core: CalendarBlocks.swift, CalendarBlockEventKit.swift, CalendarBlocksController.swift. Tests: CalendarBlocksTests. [APPLE-ONLY: EventKit]
83. Calendar links. Tests: CalendarLinkTests. [PORTABLE]
84. Calendar selection and linking keys `planner.linked.*`, `planner.calendar.*`. Views: PlannerSettings.

## L. Collaboration, teams, comments, audio, files
85. Shared projects, collaborators, invitations (`mac.pendingInvitations`), assignment ("Assign Shared Tasks…", "Move shared task…"). Core: Collaboration.swift 848, TaskAssignment. Views: Editors.swift (CollaboratorsView, InvitationsView). Tests: CollaborationTests, MoveAssignmentIntentTests, TaskAssignmentProvenanceTests. [PORTABLE]
86. Shared comments and conversation, mentions inbox. Core: SharedComments.swift 580, ConversationStore. Views: SharedConversationView. Tests: SharedCommentsTests. [PORTABLE]
87. Audio comments. AAC/m4a record, vault, publish with journal. Core: AudioComments 278, AudioCommentVault 877, AudioCommentPublishing 662, AudioCommentCapture 1348, AudioCommentMedia. Views: AudioCommentDraftView 680 plus conversation, publication, pending views. Tests: AudioCommentTests, AudioCommentVaultTests, AudioCommentPublishingTests. [APPLE-ONLY: AVFoundation] -> [WINDOWS-EQUIVALENT: MediaCapture / NAudio, m4a via Media Foundation]
88. Shared files. TaskFileUpload. See 27.
89. Teams. Core: TeamWorkspace, TeamTaskBatch 1120, TeamCompletionDraft 828, TeamCompletion, TeamProjectAccess. Views: TeamTemplateLibraryView, TeamWorkflowRunView, TeamProjectManagementView, TeamProjectAdoptionView, TeamOrganizationView, TeamTask* editors. UI gated by TeamOrganizationAvailability. Tests: TeamCompletionBatchTests, TeamCompletionTests, TeamWorkspaceTests, TeamProjectAdoptionTests, TeamTaskBatchTests, others. [PORTABLE]
90. Activity history. Core: TaskActivity.swift 1894. Tests: TaskActivityTests. [PORTABLE]

## M. Templates and workflows
91. Project templates ("Save as Template…", template library), workflow templates, project organization. Core: ProjectWorkflows.swift 2104. Views: WorkflowViews.swift 1633 (TemplateLibraryView). Tests: ProjectWorkflowsTests (108), WorkflowCSVTests, WorkflowUndoServiceTests, WorkflowCaptureUndoTests. [PORTABLE]
92. Team template library and workflow runs. [PORTABLE]
93. Archived projects. [PORTABLE]

## N. Imports, exports, backups, print
94. Import: Todoist (API token), Things (AppleScript read), TickTick (file), Reminders (EventKit). Core: Imports/ImportPreview 418, RemindersImport 209, ThingsImport 189, TickTickImport 335, TodoistImport. Views: ImportSheet 506, ImportSources 524, ImportWriter 175. Tests: ImportMappingTests, TodoistImportTests. Todoist/TickTick [PORTABLE]; Things [APPLE-ONLY: AppleScript]; Reminders [APPLE-ONLY: EventKit] (Windows alternative: Microsoft To Do via Graph).
95. Backups. Versioned JSON export; restore preview with policies "Keep current edits" / "Use backup values"; encrypted manual and daily recovery copies (20-copy retention); BackupVault with per-account key; "Preserved workspaces", "Unsent task edits". Core: Backups.swift 1219. Views: BackupTools.swift 589. Tests: BackupTests, BackupV3Tests, BackupFileReadTests. [PORTABLE] (key in [WINDOWS-EQUIVALENT: DPAPI/Credential Locker])
96. Print and export. Core: PrintDocument.swift 207, TaskPrintRenderer, TaskRowCSV. Views: PrintReviewView 417 ("Print or Export…" ⌘P). Tests: PrintDocumentTests. [APPLE-ONLY: AppKit print] -> [WINDOWS-EQUIVALENT: Print dialog / PDF via XPS]
97. Sync and offline. Local JSON cache plus mutation queue, incremental reads, auto-merge. Core: Store.swift 7315, Backend.swift 1971. Tests: SyncSchedulingTests, SyncAutoMergeTests, IncrementalWorkspaceReadTests. [PORTABLE]

## O. Automation
98. API keys / automation access. Scopes tasks:read ("Read tasks"), tasks:create ("Create tasks"), tasks:update ("Edit task details and checklists"), tasks:complete ("Complete and reopen tasks"), tasks:delete ("Delete tasks"). Core: AutomationAccess.swift 434. Views: AutomationAccessView 476. Tests: AutomationEnrollmentTests. [PORTABLE]
99. Webhooks ("Task connections"). Events task.created, task.updated, task.completed, task.reopened, task.deleted; delivery history. Core: WebhookAccess.swift 281. Views: WebhookAccessView 564. [PORTABLE]
100. Email capture (see 19).
101. MCP and agents. Main switch "Let AI agents use Taskfold on this Mac" (default off); confirm threshold 10 tasks; "added by" 24 h; log retention 30 d. Tools list_tasks, get_task, list_projects, add_tasks (max 25/call), update_task, complete_task, reopen_task, get_day, propose_schedule; delete never granted. Core: AgentAccess 573; Agents/AgentRuntime 482, AgentTools 401, MCPProtocol 319, AgentSocketServer 138 (user-only Unix socket), AgentPrompts, AgentText, AgentTaskAccess; TaskfoldMCP/main.swift 250 (stdio MCP started `taskfold-mcp --connection <code>`, code like "7Q4-K2M"). Views: AgentsSettings 513, AgentActivityView. Tests: AgentAccessTests, MCPProtocolTests, AgentTextTests. Logic [PORTABLE]; Unix socket [WINDOWS-EQUIVALENT: named pipe with user ACL / AF_UNIX on Win10+].

## P. On-device AI
102. FoundationModels wrapper (OnDeviceAssistance.swift 27; no cloud fallback; OnDeviceAIStore). Used by brain dump, smart reschedule notes, Suggest steps, filter assistance, Talk it out. [APPLE-ONLY: FoundationModels] -> [WINDOWS-EQUIVALENT: Windows AI APIs / Phi Silica / ONNX]. All deterministic fallbacks [PORTABLE].

## Q. Search and command palette
103. Finder (⌘K / ⌘F). 640x460, placeholder "Search tasks, projects, labels, and commands"; commands New Task ⌘N, New Project ⇧⌘N, Plan Today ⌥⌘P, Start Focus, Filter Current List ⇧⌘F; destinations Today, Inbox, Someday, Habits, Upcoming, Calendar, All Tasks, Completed, projects, labels, filters; footer "↑↓ choose · ↩ open · esc close · up to 80 task matches"; Ctrl-N / Ctrl-P navigate; recent searches (6) in `recentSearches`. Core: CommandRanking.swift 84 (exact title, prefix, word prefix, substring, initials/subsequence, keyword, detail; destinations boost 30, commands 40, completed -40). Views: FinderView. Tests: CommandRankingTests. [PORTABLE]
104. Toolbar search scopes "This list" / "Everywhere". [PORTABLE]

## R. Widgets, share, Spotlight, Shortcuts, Handoff
105. Widgets (TaskfoldWidgets, 1999 lines): Today, Focus, Week ahead, Quick capture, Deadline radar, A small window, My list, Day capacity, Inbox reset, Pinned note, Focus session, Project pulse; Controls Add Task, Open Today, Focus timer. Tests: WidgetListTests, WidgetSignatureCacheTests, WidgetPublicationTests, WidgetActionTests, CapacityWidgetTests. [APPLE-ONLY: WidgetKit/ControlWidget, App Group] -> [WINDOWS-EQUIVALENT: Windows Widgets board (Adaptive Cards) / Live Tiles-less taskbar flyout]
106. App Intents / Shortcuts: Add Task, What's Due Today, Complete Task, Search Tasks. Core: Intents.swift 491. Tests: IntentLogicTests. [APPLE-ONLY: AppIntents] -> [WINDOWS-EQUIVALENT: App Actions / protocol URIs]
107. Spotlight indexing (ids `task:<id>`, `project:<id>`; spotlight-index.json). Core: SpotlightIndexing.swift 238. Tests: SpotlightIndexingTests. [APPLE-ONLY: CoreSpotlight] -> [WINDOWS-EQUIVALENT: Windows Search indexer / property handlers]
108. Handoff (activity type `com.dbakp.taskfold.continue`). Core: HandoffActivity. Tests: HandoffActivityTests. [APPLE-ONLY: NSUserActivity] -> [WINDOWS-EQUIVALENT: Phone Link / Timeline-less: skip]
109. Share extension (see 18). Dock/jump: [WINDOWS-EQUIVALENT: Jump List].
110. Live Activity stub (LiveActivityStub.swift) and SystemControls. [APPLE-ONLY: ActivityKit] skip.

## S. Account management
111. Sign in, sign up, Google OAuth, email code reset/confirmation, local mode, local-to-cloud migration. Core: Identity.swift, Backend.swift. Views: AuthView 602. Tests: AuthEntryTests, LocalModeDefaultsTests. [PORTABLE]
112. Profile (display name, avatar), change email/password, password reset email, delete account with locks. Core: AccountRemoval.swift 337. Views: AccountSecurityViews 120. Tests: AccountRemovalTests. [PORTABLE]
113. Privacy facts and controls. Core: PrivacyFacts. Tests: PrivacyFactsTests. [PORTABLE]
114. Appearance and accent. Eight accents (rose "Crimson" 0.784/0.063/0.180, coral 0.96/0.36/0.30, amber 0.95/0.60/0.10, moss 0.24/0.62/0.40, teal 0.10/0.60/0.62, sky 0.16/0.50/0.92, indigo 0.36/0.36/0.86, plum 0.62/0.30/0.72); custom "custom:RRGGBB"; adaptiveAccent adjusts to 4.5:1 contrast against 0.20 (dark) or 0.92 (light). [PORTABLE]

---

# 3. Design system

## 3.1 Colour tokens (Core/Brand.swift 221; pairs light / dark)
| Token | Light | Dark |
|---|---|---|
| crimson | #C8102E | #FF4F6B |
| crimsonOnTint | #9E0C24 | #FF7A8F |
| ink | #1C1A1B | #F3EFF0 |
| secondary | #6E6A6C | #A39C9F |
| ground | #FBFAF9 | #141113 |
| surface | #FFFFFF | #2C2629 |
| cell | #FFFFFF | #1F1B1C |
| onCrimson | #FFFFFF | #141113 |
| crimsonFill | #C8102E | #E0284A |
| onCrimsonFill | #FFFFFF | #FFFFFF |
Opacities: track 0.08 / 0.10, suggestion 0.25, event 0.05 / 0.08.
Project palette: Blue #2F5BD3 / #6F93FF; Teal #0B7B73 / #3FC2B6; Amber #C77B12 / #F0A43A; Violet #7A3E9D / #B07BD6; Moss #4F7A2A / #8BBE5A; Indigo #4338A8 / #B3A8F7; Sky #1A6FA3 / #5DB6EC; Slate #4A5568 / #A0AEC0; inbox "Ink" #6E6A6C / #A39C9F. Stored colours map to nearest hue in OKLCh (hue angle first, lightness tie-break); chroma < 0.04 = Slate; none = FNV-1a of project id mod 8.
Palette aliases (Views/DesignTokens.swift 241): textPrimary ink; textSecondary secondary; textTertiary ink 0.40/0.45; surface ground; surfaceRaised controlBackground; surfaceSunken ink 0.08/0.10; danger red; success green; dateOverdue crimson; selectionFill ink 0.06/0.10; hoverFill 0.05/0.06; chipFill 0.07/0.10; tray 0.045/0.04; tooltip ink on ground; card Brand.surface. Priority colours: P1 crimson, P2 crimson 0.6, P3 ink 0.55/0.6, P4 secondary.

## 3.2 Type scale
- Fraunces-SemiBold.ttf (opsz 72) and Fraunces24pt-SemiBold.ttf (opsz 24) in Resources/Fonts (OFL licence) for titles; SF elsewhere; never SF Expanded. Windows: bundle Fraunces, use Segoe UI Variable for body.
- Titles: screenTitle 17 (doc), contentTitle 28, inspectorTitle 20, displayTitle 34 (opsz 72), heroTitle 30, emptyTitle 22.
- Body: sectionHeader body semibold; taskTitle body; taskNote subheadline; taskMeta footnote monospaced digits; chip caption medium; badge caption2 semibold monospaced digits; ringFigure callout; dateLine body; blockTime caption; heroFigure title3 semibold; heroMeta callout; rowEstimate footnote.

## 3.3 Spacing, radii, sizes
- Space: xxs 2, xs 4, s 8, m 12, l 16, xl 20, xxl 24, xxxl 32.
- Radius: xs 4, s 6, m 10, l 14, xl 20. CardSurface radius 10 with hairline.
- Sizes: checkbox 18; icons S 12, M 14, L 18; rowMinHeight 32; row vertical padding roomy 8 / compact 6 (default compact); row horizontal 12; contentMaxWidth 720; planTrayWidth 290; estimatePip 3x16 (open opacity 0.55); ringDropScale 1.08. Ring: size 72, done 10, open 6, gap 2, remainder 1.
- Sidebar 200/230/320; popover 440; batch editor 360; finder 640x460; quick add 560; settings 620; auth panel 320 + form 300.

## 3.4 Icons
SF Symbols used (map to Fluent icons): sun.max, tray, calendar.day.timeline.left, calendar, tray.full, person.crop.circle.badge.checkmark, moon, moon.fill, moon.zzz, arrow.trianglehead.2.clockwise, checkmark.circle, folder.fill, tag.fill, number, star, line.3.horizontal.decrease.circle, line.3.horizontal.decrease, list.bullet, rectangle.split.3x1, at, checklist, chart.xyaxis.line, square.stack.3d.up, square.and.arrow.down, pin, chart.bar, archivebox, info.circle, plus, sunrise, beach.umbrella, calendar.badge.clock, flag, flag.checkered, hourglass, repeat, person.crop.circle.badge.plus, lock, paperclip, text.bubble, sparkles, bell, timer, gearshape, paintpalette, powerplug, person.crop.circle, hand.raised, chevron.left, chevron.right, checkmark, arrow.uturn.forward.

## 3.5 Animation (Views/Motion.swift, Transitions.swift)
- Springs: layout 0.3 s bounce 0.08; quick 0.18/0.04; lift 0.22/0.14; settle 0.32/0.1; track interactiveSpring response 0.14 damping 0.9. Reduce Motion: easeInOut 0.12.
- Durations: stagger 0.04, micro 0.08, quick 0.15, fast 0.25, medium 0.35, slow 0.4, verySlow 0.5. smoothOut = cubic-bezier(0.22, 1, 0.36, 1) over 0.25. Distances 4/6/8/12/30; scales 0.96/0.97/0.98/0.99; blur 2/3/8.
- Press style scales 0.985 and dims to 0.88; Glyph style 0.86; HoverHighlight 0.05. Recipes: text swap, number pop-in, drawn check, shake, shimmer.
- Sounds: complete.wav, complete-ring.wav at 0.5 (`playCompletionSound`). Haptics: tick, drop, complete, celebrate.

---

# 4. Local persistence

## 4.1 UserDefaults keys
appearance, accent, defaultView, mac.taskDensity, showDayRing, mac.savedAccents, playCompletionSound, showInMenuBar, showMenuBarTitle, quickAddShortcut, localMode, localModeRepair.v1, onboardingSeen, recentSearches, linkTitles, showBlockedTasks.today|upcoming, mac.rowGesture.leading|trailing|fullSwipe, mac.collapsedProjectSections, mac.sidebar.projectsExpanded|filtersExpanded|labelsChoice|browseExpanded, mac.calendarDayPanel, calendarMode, macSection, mac.pendingInvitations, mac.somedayLastReview, somedayLastReview, mac.scheduleCalendarOfferSeen, mac.taskListEngine, weeklyReviewReminder|Weekday|Minutes, voiceDraft.locale, pomodoro.*, remindersEnabled, taskfold.holidays.defaultCountry|defaultCountryName|defaultMode|avoidWeekends, calendarBlocks.enabled, planner.linked.*, planner.calendar.*, dailyBackups.*, lastGoalCelebration.*, momentumLevel.*, momentumStreakDay.*, accountRemoval.pending.*, taskfold.focusFilter.v1, mac.view.*, taskfold.snooze.minutes.*. [WINDOWS-EQUIVALENT: ApplicationData.LocalSettings or settings.json]

## 4.2 Application Support/Taskfold/ files
`<userID>.json` (or `signed-out.json`) task cache; Backups/ (per-account vaults: index.json, encrypted copies, "Preserved workspaces", "Unsent task edits", "Team template requests", "Shared workflow requests", "Team drafts"); spotlight-index.json; AudioCommentsPrivate/<owner>/; PrivateAudioDrafts; AudioPublicationJournal/; LocationPrivate/state-v1.json (writer lock); AccountRemovalLocks/; TeamCommandLocks/; focus-control.json. [WINDOWS-EQUIVALENT: %LOCALAPPDATA%\Taskfold]

## 4.3 Keychain items
- Session: service "com.taskfold.ios.session", account "supabase", AfterFirstUnlockThisDeviceOnly.
- Bundle-scoped services `<bundle>.` + calendar.oauth, team-project-commands, team-task-moves, team-project-adoption, project-file-preparation, team-commands, email-addresses, webhook-enrollment, automation-enrollment.
- Per-account backup device key; agent connection secrets (`secretReference`).
[APPLE-ONLY: Keychain] -> [WINDOWS-EQUIVALENT: Credential Locker / Windows Credential Manager / DPAPI]

## 4.4 Entitlements
Sandbox, network client, user-selected files read/write, print, calendars, audio-input, microphone, time-sensitive notifications, push (aps), App Group `group.com.dbakp.taskfold`, keychain access group.

## 4.5 Server-side
Supabase: `profiles.preferences` jsonb (onboarding), `view_orders` reserved rows, `focus_sessions`, tasks table columns above. Backend contract in Core/Backend.swift. [PORTABLE]

---

# 5. Ten most intricate Core files (for porting) and their tests
Tests in `TaskfoldTests/` (255 files; counts are `@Test`/`func test` approximations).

| # | Core file (lines) | Why intricate | Test files (approx. tests) |
|---|---|---|---|
| 1 | Models.swift (3410): QuickEntry :1073, QuickEntryContext :1400, References :1471, QuickReminderText :2852, TaskCompletion :2499, DayPlacement :2130, TaskPlanning :2405 | NL grammar, completion and recurrence semantics | NaturalDateTests 29, QuickEntryReferencesTests 28, QuickReferenceCompletionTests 19, QuickPlanningCompletionTests 19, QuickCompletionBoundsTests 11, TaskCompletionTests 9, CompletionRevisionTests 15, CoreTests 13 |
| 2 | Filters.swift (1265): FilterParser :877 | Full grammar, precedence, limits, JSON ops | FilterTests 97, FilterAssistanceTests 25, LocalFilterDescriptionTests 19, FilterReviewSummaryTests 11 |
| 3 | Reminders.swift (1306) | Spec versions 1-7, time zones, schedules | ReminderTests 56, ReminderDeviceTests 31, ReminderIntervalScheduleTests 13, IntervalReminderTests 11, ReminderPresentationTests 12, TimeSnoozeTests 10, ReminderTravelTests 11 |
| 4 | Backups.swift (1219) | Versioned format, restore policies, encryption | BackupTests 58, BackupV3Tests 15, BackupFileReadTests 16 |
| 5 | ProjectWorkflows.swift (2104) | Templates, workflows, multi-line capture, undo | ProjectWorkflowsTests 108, WorkflowCSVTests 24, WorkflowUndoServiceTests 12, WorkflowCaptureUndoTests 11 |
| 6 | Planner.swift (751) + Recurrence.swift (435) | Working hours, capacity, rolling recurrence | PlannerTests 41, SchedulePlanTests 18, RecurrenceTests 29 |
| 7 | DayPlan.swift (919) + SmartReschedule.swift (368) | Greedy planners with skip reasons | DayPlanTests 33, SmartRescheduleTests 30 |
| 8 | TaskTree.swift (700) | Subtask hierarchy, ordering, indent | TaskTreeTests 37, ChildRowSatellitesTests 19, LegacySubtaskConversionTests 10 |
| 9 | Habits.swift (425) + Momentum.swift (406) | Streaks, vacation, scoring | HabitsTests 32, MomentumTests 35, CraftMomentsTests 16 |
| 10 | LocationReminders.swift (1511) / TeamTaskBatch.swift (1120) | State machines, locking, recovery | LocationReminderTests 31, LocationRepeatTests 16, LocationHandoffRecoveryTests 21; TeamTaskBatchTests 42, TeamCompletionBatchTests 130 |

Other large Core files: Store.swift 7315 (sync, undo, mutation queue; SyncSchedulingTests 31, SyncAutoMergeTests 12), Backend.swift 1971, TaskActivity.swift 1894 (TaskActivityTests 37), TeamCompletionDraft 828 (TeamCompletionTests 116), Collaboration 848, NoteMarkup 338 (34), WeeklyReview 340 (28), Pomodoro 323 (26), FocusSession 268 (28).
Largest test files overall: TeamCompletionBatchTests 130, TeamCompletionTests 116, ProjectWorkflowsTests 108, FilterTests 97, AudioCommentVaultTests 85, TeamWorkspaceTests 73, BackupTests 58, ReminderTests 56.

Recommended porting order for a Windows build: (1) QuickEntry + Recurrence + Filters + Planner as a shared library with the Mac test cases translated as fixtures, (2) Store/Backend sync against the same Supabase, (3) shell UI, (4) reminders via toasts, (5) planning flows, (6) collaboration, (7) integrations (calendars, imports), (8) agents/MCP, (9) AI features with a Windows AI backend.
