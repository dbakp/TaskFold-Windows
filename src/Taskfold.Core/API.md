# Taskfold.Core: which type to use for which job

A map for UI engineers, not an exhaustive reference. Everything lives in the namespace `Taskfold.Core`. Rows are
`System.Text.Json.Nodes.JsonObject` exactly as synced (snake_case columns); there are no row classes. Times are
`DateTimeOffset`, civil days are `DateOnly` (or the `yyyy-MM-dd` key string), zones are `TimeZoneInfo`.

Rule of thumb: pure logic returns plain values or `RowEdit`s. A UI never writes rows itself: it turns edits into
`Mutation`s, passes them through `MutationCapture.Prepare`, and queues them (`SyncEngine`, `Snapshot.Apply`).

## Folders

| Folder | Contents |
| --- | --- |
| `Foundation/` | `Row`-level primitives, `Mutation`, `Snapshot`, `Rec`, `Wire` (do not change the public API) |
| `Sync/` | backend, queue, conflicts, `MutationCapture`, `SyncEngine`, `TaskCompletionRevision` |
| `Logic/` | quick entry, recurrence, completion, tree, planning, reminders, notes, day plan |
| `Views/` | list queries, scopes, saved views, calendar and board layout, search, `SchedulePlan` |
| `Filters/` | filter language: parse, evaluate, group |
| `Platform/`, `Design/` | OS integration, brand tokens |

## Parse quick entry

`QuickEntry` (Logic/QuickEntry.cs). Parse once per keystroke; read `Updates` (fields to write) and `Tokens` (highlight spans).

```csharp
new QuickEntry(string input, DateTimeOffset now, TimeZoneInfo zone, ISet<string>? disabled = null,
               QuickEntryContext? context = null, JsonObject? task = null)
JsonObject Updates                         // fields found in the text
List<QuickEntryToken> Tokens               // (Group, Text, Label, Start, Length)
List<string> Warnings
JsonObject Applying(JsonObject task)       // task with Updates merged (what Save writes)
JsonObject FieldPreview(JsonObject task)   // same, for the live preview
new QuickEntryContext { Projects, Sections, Labels, Members, DatePreferences }   // lookup data for #project @label +person
```

## Compute lists (Today, Inbox, Upcoming, project, label, saved filter, completed)

`TaskLists` (Views/Lists.cs). Build one `ListSource` from the snapshot and one `ListQuery` per view.

```csharp
new ListSource { Tasks, Projects, Sections, Labels, SavedViews, ViewOrders, UserId, Context, BlockedIds, Pool }
new ListQuery  { Scope, Text, IncludeCompleted, Priority, Sort, Today, TimeZone, SelectedDay, LabelName, Now, FocusProjects, ShowBlocked }
TaskLists.Matching(ListSource source, ListQuery query)                         -> List<JsonObject>
TaskLists.Today(ListSource, ListQuery, IReadOnlyList<string>? eveningIds = null) -> List<ListSection>
TaskLists.Upcoming(ListSource, ListQuery, DateOnly today, int horizonDays = 14)  -> List<ListSection>
TaskLists.Inbox / AllTasks / CompletedTasks / AssignedToMe(ListSource, ListQuery) -> List<JsonObject>
TaskLists.CompletedByDay(ListSource, ListQuery)                                -> List<ListSection>
TaskLists.Label(ListSource, ListQuery, string labelId)                         -> List<ListSection>
TaskLists.SavedFilter(ListSource, ListQuery, string viewId, string grouping)   -> List<ListSection>
TaskLists.Project(ListSource, ListQuery, string projectId)                     -> List<ListSection>
TaskLists.Sidebar(ListSource, ListQuery)                                       -> SidebarCounts
TaskLists.Ordered(IReadOnlyList<JsonObject> tasks, string key, string sort, IEnumerable<JsonObject> viewOrders)
TaskScope.Today | Inbox | Upcoming | All | Completed | Project(id) | Label(id) | Saved(id)   // which list
TaskTreeDisplay.Outline(IEnumerable<JsonObject> rows, ISet<string>? collapsed = null, bool includeCompleted = true) -> List<OutlineRow>   // nested rows
GlobalSearch.Results(GlobalSearch.Catalog catalog, string query) -> List<SearchResult>   // command bar and search
CommandRanking.Rank(IReadOnlyList<CommandCandidate> candidates, string query, int? limit = null) -> List<CommandMatch>
```

## Complete or reopen a task

`TaskCompletion` for a single task, `TaskTree` when subtasks and undo matter (use this one from the UI).

```csharp
TaskTree.PlanCompletion(JsonObject task, IReadOnlyList<JsonObject> tasks, DateTimeOffset now, TimeZoneInfo zone, string? account = null)
    -> TreeCompletionPlan?   // Edits (RowEdit list: head, cascaded children/ancestors, recurring successor rows), Inverse (one Undo), Cascaded
TaskTree.Completion(...)     -> CompletionPlan?        // same without the inverse
TaskCompletion.Toggle(JsonObject task, IReadOnlyList<JsonObject> tasks, DateTimeOffset now, TimeZoneInfo zone, string? account = null) -> List<RowEdit>
TaskCompletion.SuccessorId(string parent, string day) -> string   // deterministic id of the next occurrence
```

A null plan means nothing to do (heading, unknown kind, no id).

## Save an edit (the write path)

`RowEdit` is the planned change (table, record, method, fields, before/after, baseline). `Mutation` is what the queue stores.

```csharp
RowEdit.Patch(JsonObject before, JsonObject fields, string? id = null) / Insert(JsonObject row, string? id = null) / Delete(JsonObject before, string? id = null)
RowEdit.ToMutation() -> Mutation                         // keeps the action id, baseline, InsertOnly
MutationCapture.Prepare(Mutation mutation, JsonObject? existing, TimeProvider? time = null) -> Mutation   // run before queueing: scheduled_at, baseline, generation, completion_version
MutationCapture.ForSave(string table, JsonObject edited, JsonObject? existing, JsonObject? baseline = null, TimeProvider? time = null) -> Mutation?   // editor Save; null = nothing changed
MutationCapture.ForPatch(string table, JsonObject existing, JsonObject fields, TimeProvider? time = null) -> Mutation
MutationCapture.ForDelete(string table, JsonObject lastRead) -> Mutation
MutationCapture.NewTask(string userId, string? projectId = null, DateOnly? date = null, TimeProvider? time = null) -> JsonObject
snapshot.Apply(Mutation change)                           // optimistic local apply (SnapshotSyncExtensions)
TaskPlanning.Fields(JsonObject fields, JsonObject? existing, TimeZoneInfo deviceZone) -> JsonObject   // recompute scheduled_at; 2-arg overload uses the local zone
```

Pipeline for every task write: `TaskCompletion/TaskTree/... -> RowEdit -> ToMutation() -> MutationCapture.Prepare(m, snapshot.Find("tasks", m.RecordId)) -> snapshot.Apply(m) + queue`.
Covered end to end by `tests/.../Sync/EditPipelineTests.cs`.

## Reorder

```csharp
OrganizationOrder.Order(string table, IReadOnlyList<JsonObject> rows, IReadOnlyList<string> ids, string? projectId = null) -> List<Mutation>   // one ORDER command (projects, sections(+projectId), saved_views, favorites); empty when nothing moves; throws StaleListException
OrganizationOrder.Changes(string table, rows, ids) -> List<RowEdit>      // per-row order_index PATCHes
OrganizationOrder.Apply(IReadOnlyList<JsonObject> rows, IReadOnlyList<string> ids, string? projectId = null) -> List<JsonObject>   // local preview of the order
OrganizationOrder.Sorted(IEnumerable<JsonObject> rows) -> List<JsonObject>
MutationCapture.Order(string table, IReadOnlyList<string> ids, string? projectId = null) -> Mutation      // when you already know the ids
new TaskTree(tasks).Move(string id, string? parent, TreePosition? position = null) -> List<TreeEdit>   // reparent / reorder a subtask; also MoveToProject(id, project, section)
TaskTree.Edits(IEnumerable<TreeEdit> edits, IReadOnlyList<JsonObject> tasks) -> List<RowEdit>           // turn tree edits into writes
DayPlacement.Changes(JsonObject task, string day, IReadOnlyList<string> orderedIds, string? before, TimeZoneInfo zone) -> List<RowEdit>   // drop a task on a day
ViewOrderKeys.Upsert(string key, IEnumerable<string> ids, IReadOnlyList<JsonObject> rows, string account, string fullMessage = ...) -> RowEdit   // store a manual list order
```

## Recurrence summary

```csharp
Recurrence.Summary(JsonObject pattern) -> string                      // "Every 2 weeks · Mon, Wed · Until 2027-01-01"
Recurrence.Valid(JsonObject pattern) -> bool
Recurrence.Next(JsonObject task, TimeZoneInfo zone, DateTimeOffset? completion = null) -> DateOnly?
Recurrence.Preview(JsonObject task, DateOnly completion, int limit = 5) -> List<DateOnly>
```

## Reminders due

```csharp
DueReminder.Events(IEnumerable<JsonObject> tasks, TimeZoneInfo zone, DateTimeOffset now, ISet<string>? channels = null) -> List<DueReminder>   // fire now
DueReminder.Plan(IEnumerable<JsonObject> tasks, DateTimeOffset now, TimeZoneInfo zone, int limit = 60) -> List<DueReminder>                     // schedule ahead (OS notifications)
DueReminder.Validated(IEnumerable<JsonObject> tasks, string taskId, string specId, string signature, DateTimeOffset? originalAt, TimeZoneInfo zone) -> DueReminder?   // re-check on click/snooze
ReminderSpec.Relative(int minutes, ...) / Absolute(DateTimeOffset at, ...) / Recurring(...) / Interval(...)    // build a spec
ReminderSpec.Append(ReminderSpec spec, JsonObject task) -> bool                                               // add to reminder_specs
```

## Filters

```csharp
FilterParser.ParseExpression(string expression, FilterContext context) -> FilterRule
rule.ResultMatches(JsonObject task, FilterContext context, string today, string timeZone, bool includeCompleted = false, DateTimeOffset? now = null, IReadOnlySet<string>? parents = null) -> bool
FilterRule.FromDocument(JsonNode? document) / FilterRule.CanonicalJson(JsonNode? node)      // stored form in saved_views
TaskGrouping (Filters/TaskGrouping.cs)                                  // group matched tasks by project, label, priority, date...
FilterAssistance (Filters/FilterAssistance.cs)                          // completions and diagnostics while typing a filter
```

## Calendar and board layout

```csharp
CalendarPeriods.Days(CalendarMode mode, DateOnly anchor, DayOfWeek firstWeekday) -> List<DateOnly>
CalendarPeriods.Shift(CalendarMode mode, DateOnly anchor, int pages) / Start(...) / Title(...) / MonthDays(DateOnly month, DayOfWeek first) / YearMonths(int year, DayOfWeek first)
MonthGrid.Build(DateOnly month, IEnumerable<JsonObject> tasks, DateOnly today, DayOfWeek firstWeekday, string timeZone, int titleLimit = 3) -> MonthGrid
UpcomingColumns.Build(IEnumerable<JsonObject> tasks, DateOnly today, string timeZone, int days = 7) -> List<LayoutColumn>      // board
ProjectColumns.Build(IEnumerable<JsonObject> tasks, IEnumerable<JsonObject> projects) -> List<LayoutColumn>
TaskLayout.Available(TaskScope scope) / Resolved(string stored, TaskScope scope)                                              // list | board | calendar
ViewPreferences.Read(TaskScope, savedViews, preferences) / Set(...) -> Mutation?                                              // per-scope view settings
```

Planner (day timeline) in `Logic/`: `new PlannerProductiveWork(tasks)`, then
`new PlannerDayReading(PlannerProductiveWork work, IReadOnlyList<PlannerEvent> events, DateOnly day, WorkingHours? hours, TimeZoneInfo zone, bool includeTimeline = true)`
(blocks, all-day rows, capacity, lanes, ticks);
`TaskPlanner.Fields(JsonObject task, DateTimeOffset start, TimeZoneInfo zone, int? minutes = null, string? timeZone = null)` (drag / resize, returns the PATCH fields; throws `PlannerFailure`),
`TaskPlanner.Conflicts(...)`, `PlannerTimelineItem.Layout(blocks, events, day, zone)`, `WorkingHours.FromDocument(JsonNode?)`.
"Schedule my day" proposal: `SchedulePlan.Make(IEnumerable<JsonObject> tasks, IReadOnlyList<PlannerEvent> events, DateOnly day, WorkingHours? hours, TimeZoneInfo zone, ...)`;
the placement algorithm is `DayPlan.Fit(...)` (SchedulePlan wraps it).

## Planning keys (planning lists in view_orders)

`ViewOrderKeys` (Logic/DayPlacement.cs) names every row key in the `view_orders` table; do not build the strings by hand.

```csharp
ViewOrderKeys.Scope(string preferenceKey) / Group(string projectId, string? sectionId) / Day(DateOnly) / Evening(string day)
ViewOrderKeys.PlannedDay(string day) / Shutdown(string day) / Brief(string day) / Actual(string taskId) / WidgetNote(string taskId)
ViewOrderKeys.Classify(string key) -> (ViewOrderKind Kind, string Argument)
ViewOrderKeys.ReadIds(JsonObject? row) -> List<string>
DayPlan.PlannedKey(day) / ShutdownKey(day); DayPlan.MarkPlanned(...) / MarkShutdown(...) -> List<RowEdit>
```

## Other jobs in Logic/

| Job | Type |
| --- | --- |
| Today ring, capacity, plan my day steps | `DayPlan`, `DayPlanTotals`, `CapacityRing` |
| Morning briefing, weekly review, momentum | `Briefing`, `WeeklyReview`, `Momentum` |
| Reschedule overdue work | `SmartReschedule` |
| Now / Next, inbox review | `NowNext`, `InboxReview` |
| Notes: markup, inline, links | `NoteMarkup`, `NoteInline`, `NoteText`, `Linkify`, `PinnedNotes` |
| Task breakdown into subtasks | `TaskBreakdown` |
| Due-date text and tone | `DueDateDisplay.Describe(DateOnly day, DateOnly today, bool completed = false)` |

## Notes on overlapping names

- `TaskCompletionRevision` (Sync, works on `Mutation`) and `CompletionRevision` (Logic, works on `RowEdit`) share one
  `EditBaseline` implementation; both include the repeat-rule cohort when a repeat field changes.
- `TaskPool` (Views) is the list-side record; `TaskPool.Productive(rows)` is the default and wraps `PlannerProductiveWork`.
- `TaskRow` / `CivilDay` (Filters) and `Row` / `Civil` (Logic/Foundation) are separate helper sets with different names;
  prefer `Row` and `Civil` in new code.
