# Taskfold client <-> Supabase protocol (for a Windows/.NET client)

Source repo: /Users/davidbakposada/Downloads/TaskFold/TasskFold-MacOS (ignore .worktrees/). Research was read-only. Citations are file:line within `Taskfold/` unless noted. Items marked **[UNVERIFIED]** were not read in full.

General model: the Swift client is generic. A row is `Record` = `[String: JSON]` keyed by the DB column name. There are no CodingKeys; JSON key == column name. So the "mapping" is identity. Treat unknown columns/fields as opaque and round-trip them untouched.

---------------------------------------------------------------------
## 1. Configuration
---------------------------------------------------------------------
- `Taskfold/Backend.plist` keys `URL`, `Key` (read into `[String:String]`):
  - URL = `https://zqxflydiyfjeedqvyova.supabase.co`
  - Key (legacy anon JWT, role=anon, exp 2079059649):
    `eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJpc3MiOiJzdXBhYmFzZSIsInJlZiI6InpxeGZseWRpeWZqZWVkcXZ5b3ZhIiwicm9sZSI6ImFub24iLCJpYXQiOjE3NjM0ODM2NDksImV4cCI6MjA3OTA1OTY0OX0.OjroyFdSajfuzUvO8N7wA1VntLd_dfnPnPDG1M06FKQ`
- URL must be https. Every request sends `apikey: <anon key>`, `Content-Type: application/json`, and `Authorization: Bearer <access_token>` once signed in (Backend.swift:478-674). Timeout 30 s (240 s import-todoist, 25 s hardened RPC paths).
- URL schemes (Info.plist CFBundleURLSchemes): `taskfold` (name com.dbakp.taskfold.auth). OAuth redirect = `taskfold://auth/callback`. Windows: register a `taskfold://` protocol handler or use a loopback redirect *only if* the Supabase project's redirect allow-list permits it (**[UNVERIFIED]**: allow-list is dashboard config, not in repo; supabase/config.toml has project_id only). Safest: register the `taskfold` scheme.
- Hosted guard (Backend.swift:23-84): tests are blocked from the hosted project unless TASKFOLD_ALLOW_HOSTED_TESTS=1. Project rule: never run automated tests against the hosted project. Use a dedicated test account if you must hit it.
- Feature flags (Info.plist): TaskfoldChildRowsEnabled=true (subtasks are child rows), TaskfoldTeamsEnabled=true, TaskfoldWebhooksEnabled, TaskfoldAutomationEnabled, TaskfoldAudioDraftsEnabled/PublishingEnabled=true, AudioRestoration=false, TeamAudioPublishing=false. Headings gated by TaskfoldHeadingsEnabled.
- Edge functions verify_jwt (supabase/config.toml): true for import-todoist, audio-comments, automation-keys, automation-webhooks, email-routes, project-files, task-files, task-file-maintenance, send-invitation-email. False: check-due-tasks, dispatch-reminders, delete-account (validates Bearer itself), audio-comment-maintenance, automation-tasks, dispatch-webhooks, account-removal-repair.

---------------------------------------------------------------------
## 2. Auth (GoTrue)
---------------------------------------------------------------------
All under `{URL}/auth/v1`. Headers: `apikey`, `Content-Type: application/json` (+ Bearer for authenticated ones).

| Action | Request | Notes |
|---|---|---|
| Password sign-in | `POST /token?grant_type=password` `{"email":<trim+lowercase>,"password":...}` | returns Session |
| Sign-up | `POST /signup` `{"email","password","data":{"full_name":n,"name":n}?}` | If response lacks `access_token` -> confirmation needed (6-digit email code). Client min password length 10. |
| Verify code | `POST /verify` `{"type":"signup"|"recovery","email","token":"<6 digits>"}` | returns Session |
| Resend | `POST /resend` `{"type":"signup","email"}` | |
| Reset request | `POST /recover` `{"email"}` | then verify type=recovery, then PUT /user |
| Update user | `PUT /user` `{email?,password?}` (Bearer) | change password: first re-sign-in with current password |
| Get user | `GET /user` (Bearer) | refreshes metadata (avatar etc.) |
| Settings | `GET /settings` (no Bearer) | reads `external.google` bool; client caches 24 h |
| Refresh | `POST /token?grant_type=refresh_token` `{"refresh_token":...}` | see below |
| Google PKCE exchange | `POST /token?grant_type=pkce` `{"auth_code":code,"code_verifier":verifier}` | |

Session JSON (Models.swift:1773-1820): `access_token`, `refresh_token`, `expires_at` (epoch seconds, Double; if absent = now + `expires_in`, default 3600), `user:{id,email?,user_metadata?,app_metadata?,identities?[{provider,identity_data}]}`. Persisted form: access_token, refresh_token, expires_at, user.

Refresh rules (Backend.swift:682-706): refresh when `expires_at < now+90` or after a 401 (then retry exactly once). Coalesce concurrent refreshes into one in-flight task. The refreshed user id must equal the current one. Error codes `refresh_token_not_found | refresh_token_already_used | session_expired | session_not_found` with HTTP 400/401/422 mean "must sign in again" (clear session). Refresh tokens rotate: always persist the new one atomically before using it. **Two clients of the same account have separate sessions (separate refresh tokens); never copy the Mac's token.**

Google OAuth (PKCE; Views/AuthView.swift:573-601 mac, Backend.swift:1059-1083 iOS):
1. verifier = 32 random bytes, base64url without padding; challenge = base64url(SHA256(verifier)).
2. Open browser: `{URL}/auth/v1/authorize?provider=google&redirect_to=taskfold://auth/callback&code_challenge=<c>&code_challenge_method=s256`
3. Callback `taskfold://auth/callback?code=...` (no `error` param) (`OAuthCallback.code(from:)`, Models.swift:1822).
4. `POST /token?grant_type=pkce`.

Session storage: Keychain generic password, service `com.taskfold.ios.session`, account `supabase`, value = Session JSON, AfterFirstUnlockThisDeviceOnly. Windows analogue: DPAPI-protected file or Credential Manager.

Error classification (substring match on msg/message/error_description/error): "invalid login credentials", "email not confirmed", "already registered", "rate limit", "expired or is invalid". Error body keys tried: `msg, message, error_description, error, error_code, code`.

Sign-out: client-side clear of session (+ local cache). **[UNVERIFIED]** whether it calls `POST /auth/v1/logout`; a Windows client may call it with Bearer (scope local).

Avatar: `POST {URL}/storage/v1/object/avatars/{userId}/{UUID}.jpg`, `Content-Type: image/jpeg`; public URL `/storage/v1/object/public/avatars/<path>`. Bucket public; writes only into folder named by user id.

Account deletion (edge function `delete-account`, two-step):
- `POST {origin}/functions/v1/delete-account`, headers `apikey`, `Authorization: Bearer`, `X-Taskfold-Account-Removal: 2`.
- Prepare: body `{"action":"prepare"}` -> `{prepared:true,account,proof}`.
- Execute: body `{}` plus headers `X-Taskfold-Account-Removal-Proof: <proof>` and `X-Taskfold-Account-Removal-Command: <lowercase uuid>` -> `{deleted:true,...}`. Response capped 4096 bytes; 401 = authorization required.
- Recommend NOT implementing in v1 of the Windows client.

---------------------------------------------------------------------
## 3. Tables (final schema reconstructed from supabase/migrations, 240 files)
---------------------------------------------------------------------
Client ids are lowercase UUID strings generated client-side. Timestamps written by client are ISO8601 `yyyy-MM-ddTHH:mm:ssZ` (no fractional seconds, `ISO8601DateFormatter` default); server returns Postgres timestamptz strings (accept fractional seconds and offsets; parse as instants). Dates are `yyyy-MM-dd`.

### tasks
| column | type | null/default | notes |
|---|---|---|---|
| id | uuid | pk, default gen_random_uuid() | client supplies lowercase uuid |
| user_id | uuid | not null -> auth.users | owner/creator; personal tasks: user_id = auth.uid() |
| title | text | not null | client default "" |
| description | text | null | client default "" |
| completed | bool | not null default false | |
| completed_at | timestamptz | null | trigger sets on transitions; client also sends |
| completion_version | bigint | not null default 0 | server-guarded; NEVER send in PATCH fields; POST forces 0 |
| task_generation | uuid | null | identity of this incarnation; set on POST (= mutation id lowercased); never patched; required in PATCH/DELETE baseline |
| priority | int | not null default 4, check 1..4 | 1 highest, 4 default/lowest |
| due_date | date | null | civil day; floating |
| due_time | time | null | "HH:mm[:ss]" |
| time_zone | text | null, len 1..100 | IANA id |
| scheduled_at | timestamptz | null | computed = due_date + due_time in time_zone; null if any missing |
| deadline_date | date | null | |
| duration_minutes | int | null, check 1..10080 | |
| project_id | uuid | null -> projects (on delete set null) | null = personal/inbox |
| section_id | uuid | null -> sections (set null) | |
| parent_id | uuid | null -> tasks (cascade) | subtask parent |
| child_order | double precision | null, finite | sibling order |
| labels | text[] | default '{}' | stores LABEL IDS (uuid strings) |
| reminders | text[] | default '{}' | legacy |
| reminder_specs | jsonb | not null default '[]', array <=20 | see section 7 |
| attachments | jsonb | default '[]' | |
| comments | jsonb | default '[]' | legacy inline comments (client default []) |
| is_recurring | bool | not null default false | |
| recurrence_pattern | jsonb | null | see section 7 |
| recurrence_parent_id | uuid | null -> tasks (cascade) | |
| recurrence_end_date | date | null | |
| notification_sent_at | timestamptz | null | server push dedupe; successor sets null |
| assigned_to | uuid | null -> auth.users (set null) | |
| is_heading | boolean | null default null | null/false = task, true = heading; headings must be completed=false, completed_at=null |
| waiting_on | text | null len 1..140 | |
| source_metadata | jsonb | not null default '{}' (object) | |
| created_at | timestamptz | not null default now() | |
| ~~subtasks~~ | jsonb | **DROPPED** (migration 20261117110000) | clients must not send; `LegacySubtaskColumn.outbound` strips it |

Task defaults the Mac writes on create (`Record.task`, Models.swift:172-185): id new uuid; user_id; title ""; description ""; completed false; completion_version 0; task_generation new uuid; priority 4; project_id null|id; due_date null|"yyyy-MM-dd"; created_at ISO8601 now; labels []; comments []; attachments []; reminders []; is_recurring false.

RLS: personal tasks (project_id null) require user_id = auth.uid(); project tasks use `has_project_access`. Team tasks (team projects) are not directly writable; see section 8.

### projects
id uuid pk; user_id uuid not null default auth.uid(); name text not null; description text; color text not null default '#3b82f6'; created_at; order_index int not null default 0; source_metadata jsonb default '{}'; parent_id uuid -> projects (set null); is_archived bool default false; ancestor_archived bool default false (server-computed; never send, `save()` filters it, Store.swift:2698). No team_id column (team info via RPC).
Client create fields (Views/ImportWriter.swift:50-110): `{id,user_id,name,color,order_index,description,is_archived,parent_id,source_metadata}`.

### sections
id; user_id; project_id uuid not null (cascade); name; order_index int default 0; created_at. Create fields `{id,user_id,project_id,name,order_index}`.

### labels
id; user_id; name; color default '#3b82f6' (client default "#8b5cf6"); created_at; unique(user_id,name). Create `{id,user_id,name,color}`. Tasks reference labels by id.

### profiles
id (= user_id); user_id unique; display_name; avatar_url; preferences jsonb default '{}'; created_at; updated_at; onesignal_player_id. Trigger creates a row on user creation. Write via POST/PATCH `{id,user_id,preferences}`; order key `user_id`.

### project_collaborators
id; project_id; user_id (nullable); invited_email; role enum('owner','collaborator'); status enum('pending','accepted','declined'); invited_by (nullable); created_at; accepted_at. unique(project_id,user_id), unique(project_id,invited_email). Guard trigger: owner-only invite; invited_by=auth.uid(); role collaborator; status pending on insert; lowercase email; no self-invite; invitee may only set accepted/declined.

### saved_views
id; user_id; name (1..120); query_ast jsonb `{version:"1",root:{}}`; layout list|board; grouping none|project|priority|date|deadline; sort_by manual|priority|date|deadline|duration|title; include_completed; order_index; created_at; updated_at.

### favorites
pk (user_id, id text); order_index; created_at. ids like `view:<id>`. Upsert `on_conflict=user_id,id`.

### view_preferences
pk (user_id, id text); layout list|board|calendar; grouping; sort_by; include_completed; priority_filter 0..4; overdue_collapsed; updated_at; productivity_goals jsonb; working_hours jsonb; date_preferences jsonb. Row id "insights" holds productivity_goals (written via RPC only); id "dates" holds date_preferences `{version:1,next_week 1-7,weekend 1-7}`.

### view_orders  (overloaded key/value list store)
pk (user_id, id text); `id` = key (<=300 chars); `ids` jsonb array of strings (<=10000, strings only). Keys seen: manual list-order keys, `planning:someday`, `planning:evening:<yyyy-MM-dd>`, `planning:day:<day>`, `planning:shutdown:<day>`, `planning:brief:...`, `planning:habits`, `actual:...`, `weekly:review`, `widget-note:...`. Write POST/PATCH `{id,user_id,ids}`. A Windows client should preserve unknown keys and only touch keys it understands.

### project_templates
id; user_id; name (1..160); document jsonb object with integer `version>=1`, <=2 MB; created_at; updated_at. PATCH/DELETE only through RPC `taskfold_edit_template`.

### focus_sessions
pk (user_id, id='current'); revision bigint; action_id uuid; state jsonb; updated_at. Writes only via RPC `taskfold_set_focus_session`.

### reminder_preferences
pk (user_id, id='current'); settings jsonb default `{"version":1,"snooze_minutes":60}`; updated_at. Writes via RPCs.

### task_comments / task_mentions (shared comments)
task_comments: id uuid (client supplied), task_id, task_generation, project_id, author_id, body (<=16000 bytes), mention_ids uuid[] (<=25), revision bigint, created_at, updated_at, deleted_at (tombstone: body '' and mention_ids empty). task_mentions: id, comment_id, recipient_id, created_at, read_at, revision. Read-only through REST; writes via `taskfold_write_comment` (Backend rejects direct table mutations, Store.swift:2462).

### task_dependencies
id; user_id; task_id; blocked_by_task_id; created_at; unique pair; no self-block; immutable (insert or delete only). Optional read table.

### Read-only ledgers
task_activity (+ task_activity_epoch), task_node_activity (+ _epoch), task_assignment_provenance: sequence bigint identity, kinds[], before_state/after_state jsonb etc. Never write them.

### Other
import_sources (server Todoist import). Storage buckets: `avatars` (public), `task-attachments` (private).

JSON encoding notes (PreservingJSON.swift): numbers above 2^53 or non-round-tripping decimals are preserved as raw bytes; objects with colliding keys preserved raw; exact duplicate keys are rejected; decoder strips BOM and handles UTF-16/32. A .NET client should parse numbers with `decimal`/raw JSON (System.Text.Json `JsonElement` raw text) and re-serialise unknown values verbatim; `completion_version`/`revision`/`sequence` are bigint, use `long`.

---------------------------------------------------------------------
## 4. RPCs and edge functions
---------------------------------------------------------------------
All RPCs: `POST {URL}/rest/v1/rpc/<name>` with JSON object body of named params, standard auth headers.

Used for personal-workspace sync (safe subset):
- `taskfold_workspace_boundary` `{}` -> boundary JSON (section 5).
- `taskfold_workflow_undo_capabilities` (optional; failures ignored).
- `taskfold_patch_task` `{_id uuid,_base jsonb,_changes jsonb}` -> full tasks row. (details below)
- `taskfold_delete_task` `{_id,_base}` -> `true`. Requires `_base` with at least id, user_id, title; compares the ENTIRE current row against base (defaults filled: completed false, completion_version 0, priority 4, labels [], reminders [], attachments [], comments [], is_recurring false, reminder_specs [], source_metadata {}). Any difference raises `TASKFOLD_CONFLICT: This task changed before deletion`. Missing row => returns true (idempotent). `created_at` skipped when absent from base. So send the full row you last read as `_base`.
- `taskfold_order_organization` `{_table text('projects'|'sections'|'saved_views'|'favorites'),_ids text[] (1..10000, distinct, each <=512 chars),_project text? (required iff sections),_action uuid}` -> jsonb array of whole readable table. Idempotent per (user,action id); retry with the same action id and same payload; reusing an id with different payload errors. Rows not listed keep relative order after the list; deleted rows are skipped. Sets `order_index = position-1`.
- `taskfold_set_focus_session` `{_base:{revision,action_id},_action uuid,_state jsonb|null}` -> focus_sessions row. `_base` must have exactly keys revision (integer >=0) and action_id (null iff revision 0, else lowercase uuid). Conflicts raise `TASKFOLD_FOCUS_CONFLICT:`. Retry with same action returns the row.
- `taskfold_set_productivity_goals` `{_base,_goals}`; `taskfold_set_reminder_snooze` / `taskfold_set_automatic_reminder` `{_minutes}`; `taskfold_edit_template` `{_id,_base,_changes,_delete}`.
- `taskfold_assign_task_scoped` for assignment changes on shared-project tasks.
- Comments: `taskfold_write_comment {_operation_id,_comment_id,_task_id,_task_generation,_project_id,_expected_revision,_body,_mentions uuid[] default '{}',_delete bool default false}` -> jsonb; `taskfold_mentions_summary`, `taskfold_mark_mention`, `taskfold_project_members`, `get_project_collaborators_safe` **[UNVERIFIED bodies]**.
- Reminder delivery: `taskfold_reminder_delivery_available`, `taskfold_activate_reminder_device`, `taskfold_location_handoff_*` **[UNVERIFIED]**.

Team RPCs (private schema behind these; **do not call in v1**): taskfold_teams, taskfold_team_projects, taskfold_team_project_adoption, taskfold_team_task_move, taskfold_team_task_recipients, taskfold_team_templates, taskfold_team_workflow_run, taskfold_edit_team_task, taskfold_team_task_lifecycle, taskfold_team_task_batch, taskfold_complete_team_task(s), taskfold_review/cancel_team_completion(_batch), taskfold_retire_team_provisional, taskfold_copy_team_draft, taskfold_team_audio_lifecycle_review, taskfold_audio_restore_recovery, taskfold_audio_selection_restore_recovery. Workflow undo: taskfold_undo_private_workflow / taskfold_undo_capture_workflow `{_request,_body}`.

Edge functions (`{URL}/functions/v1/<name>`): automation-keys, automation-webhooks, email-routes, audio-comments (`?action=publish|resolve|review|list|page|download|remove`), task-files (`?action=publish|resolve|cancel|download`), project-files, import-todoist, delete-account, send-invitation-email. **[UNVERIFIED]** request bodies for all except delete-account.

### taskfold_patch_task (final behaviour)
Last full definition 20261030104148, anchor-patched by 20261101201039, 20261103201254, 20261115100000. Allowed `_changes` keys: title, description, completed, priority, due_date, due_time, project_id, section_id, labels, reminders, attachments, comments, completed_at, recurrence_pattern, is_recurring, recurrence_parent_id, recurrence_end_date, notification_sent_at, assigned_to, deadline_date, duration_minutes, time_zone, reminder_specs, source_metadata, scheduled_at, is_heading, parent_id, child_order, waiting_on (NOT subtasks, NOT completion_version, NOT task_generation).
Checks in order:
1. auth.uid() not null.
2. Team content task => PT409.
3. Row must exist.
4. `_base.task_generation` must equal row's task_generation.
5. If is_heading changes: values must be jsonb booleans; `_base` must carry is_heading, completed, completed_at, completion_version.
6. Completion revision: if row.completion_version != `_base.completion_version`, accepted only when exactly base+1 AND desired values already match (lost-response retry).
7. Each key in `_changes` must exist in `_base`.
8. Timestamps compared as instants, due_time as time.
9. parent_id changed remotely and locally to different values -> PT409.
10. Per-key three-way merge (`merge_edit`): same value keeps remote; remote == base or remote == desired -> desired; objects merge per key; arrays of objects with unique `id` merge per item; otherwise raises `TASKFOLD_CONFLICT`.
Returns the updated tasks row (apply it to your cache).

Error contract: SQLSTATE `PT409` / message prefix `TASKFOLD_CONFLICT:` = review required (do not blind retry); `28000` = session authorization required (refresh/sign in); 408/429/5xx = transient, retry later with the SAME request (idempotent).

---------------------------------------------------------------------
## 5. Sync algorithm
---------------------------------------------------------------------
There is NO incremental cursor on ordinary tables. Sync = push pending queue, then full-table read. (Only activity ledgers use a sequence cursor.) Store.swift `performSync` ~3095-3260; TeamWorkspace.swift:349-420; Backend.swift:1090-1130.

Order per sync:
1. (optional) `taskfold_workflow_undo_capabilities`.
2. `POST /rest/v1/rpc/taskfold_workspace_boundary` body `{}`. If the function is missing (legacy server) fall back to plain sync.
3. While no conflict: send pending mutations one at a time in FIFO order; on success `acknowledge` and persist; stop at first conflict/failure.
4. Read all tables, then call boundary again and compare `token`; if changed, discard and restart (max 3 attempts).
5. Merge: replace local tables with server rows, then re-apply remaining pending mutations on top (optimistic replay), persist.
6. Conversations (`syncConversations`, Core/ConversationStore.swift **[UNVERIFIED]**), one-time `refreshUser` (GET /auth/v1/user), reschedule reminders.

### Reads
`GET /rest/v1/{table}?select=*&order=id&offset=N&limit=500` (`order=user_id` for profiles). Page until a page has <500 rows; hard cap 100000 rows/table. No Prefer header. Tables in `Backend.workspaceTables`: projects, sections, labels, tasks, profiles, project_collaborators, saved_views, favorites, view_preferences, view_orders, project_templates, reminder_preferences, focus_sessions, task_activity_epoch, task_activity. Optional (failure keeps held rows): task_dependencies, task_assignment_provenance, task_node_activity(+_epoch). A Windows v1 only needs: projects, sections, labels, tasks, profiles (+ saved_views/favorites/view_orders if you surface them).
Activity ledgers: `GET /rest/v1/task_activity?select=*&order=sequence.asc&sequence=gt.<cursor>&limit=500` (TaskActivity.swift:968) and `task_node_activity` same shape (:755). Cursor must strictly increase.
Deletes are visible only as row absence (tasks are hard-deleted; no tombstone/updated_at). Comments use `deleted_at` tombstones.

Client-side filtering after read (`TeamWorkspaceCache.filtering`): keep projects present in boundary; keep tasks whose project is allowed OR personal (project_id null) and owned by the account.

### Boundary
```
{workspace_boundary_protocol:1, account, native_team_reads_enabled:bool, setup_paused:bool,
 projects:[{id,team_id?,role,archived,can_send_tasks}] (sorted by id asc),
 teams:[{id,state:active|archived,revision,access_revision}],
 token: 64 lowercase hex, personal_task_types_protocol?, task_types_protocol?, task_type_lifecycle_protocol?}
```
Personal projects: role owner|collaborator, can_send_tasks true. Team projects: role manager|editor|viewer. If `native_team_reads_enabled` is false or a project has `team_id`, a v1 client should treat those projects as read-only/hidden.

### Writes (`Backend.send`, Backend.swift:1222-1405)
Routing in order:
- Activity tables: read-only (rejected).
- tasks PATCH: requires a baseline covering every changed key; touching completed/completed_at/is_heading also needs non-negative integer `baseline.completion_version`. -> `rpc/taskfold_patch_task {_id,_base,_changes}` (or `taskfold_assign_task_scoped`). Response = full row.
- tasks DELETE: `rpc/taskfold_delete_task {_id,_base}`; expects `true`. Without a full baseline the client first checks `GET /rest/v1/tasks?id=eq.<id>&select=id`.
- ORDER mutation: `rpc/taskfold_order_organization`.
- focus_sessions: `rpc/taskfold_set_focus_session`.
- view_preferences id=insights with productivity_goals: `rpc/taskfold_set_productivity_goals`.
- project_templates PATCH/DELETE: `rpc/taskfold_edit_template`.
- reminder_preferences POST: `rpc/taskfold_set_reminder_snooze` | `rpc/taskfold_set_automatic_reminder` `{_minutes}`.
- Team-scoped tasks: `taskfold_edit_team_task`, `taskfold_team_task_lifecycle`, `TEAM_COMPLETE`, `TEAM_BATCH` (skip in v1).
- Everything else (POST upsert): `POST /rest/v1/{table}?on_conflict=id` (use `on_conflict=user_id,id` for favorites, view_preferences, view_orders, reminder_preferences) with header `Prefer: resolution=merge-duplicates,return=representation`.
  - Insert-only (new task, `insertOnly`): `Prefer: handling=strict,resolution=ignore-duplicates,missing=default,return=representation`. If the returned array is empty (duplicate), verify with `GET /rest/v1/{table}?id=eq.<id>&user_id=eq.<owner>&select=*`.
  - Non-POST on plain tables: `PATCH|DELETE /rest/v1/{table}?id=eq.<id>` with `Prefer: return=representation`; DELETE has no body. `id` percent-encoded.
- 401 -> refresh token, retry once.

New task = POST insert-only with the full default field set; the mutation id lowercased becomes `task_generation` (so a retried POST is idempotent and an id reused after delete is detectable).

### Offline queue (Models.swift Mutation/Snapshot)
`Mutation {id: UUID, table, recordID, method (POST|PATCH|DELETE|TEAM_COMPLETE|TEAM_BATCH|ORDER), fields:{...}, baseline?:{...}, insertOnly?, reminderPreferenceField?, organizationOrder?, orderRecovery?, teamTaskScope?, teamTaskBatch?, teamCompletion?, workflowRun?}`. `Snapshot {tables:[String:[Record]], pending:[Mutation], ...}` persisted locally. Flow: apply optimistically (`Snapshot.apply`), append to pending, persist, kick sync; send FIFO; remove on success; `mergeRemote` replays pending over fresh server reads.
Optimistic apply specifics (Models.swift:771-840): POST on tasks forces completion_version=0; local completion_version increments when completed/completed_at/is_heading change; task_generation set only on POST.
`TaskCompletionRevision.capturing` (~Models.swift:392): tasks POST -> completion_version=0, task_generation=mutation.id lowercased if missing, insertOnly; tasks PATCH -> strip completion_version and task_generation from fields and build baseline from the pre-edit row (values for changed keys + task_generation + completion_version + is_heading/completed/completed_at where relevant).
`editBaseline(for:from:)` is used by `Store.save` (Store.swift:2681-2721): diff edited record vs baseline/existing; drop `completion_version`, `ancestor_archived`, and (when existing) `task_generation`; PATCH when the row exists locally else POST.

### Conflict resolution
- Server is authority via `merge_edit` three-way merge (base = what client last saw, desired = client value, remote = current).
- Client `SyncAutoMerge` (Models.swift:673-717): up to 4 rebase attempts, then keeps synced version (after backup). Deletion wins over edits; queued edits to a deleted task are dropped.
- Local-edit echo window 15 s.

### Timings (SyncTiming, SyncScheduling.swift)
realtime debounce 250 ms; safety poll 600 s joined / 60 s realtime down / 900 s suspended; poll slice 30 s; realtime freshness 75 s; full reconcile 540 s; deep history read 6 h; activity overlap 600 s; reconnect backoff 1 s doubling cap 300 s jitter 75-100 %; iOS bg grace 20 s; macOS inactive grace 300 s; syncing indicator delay 500 ms. Local commit triggers `syncAutomatically()` immediately after persisting.

---------------------------------------------------------------------
## 6. Realtime
---------------------------------------------------------------------
Backend.swift:1432-1479, SyncScheduling.swift:55-74. Supabase Realtime (Phoenix, vsn 1.0.0).
- URL: `wss://zqxflydiyfjeedqvyova.supabase.co/realtime/v1/websocket?apikey=<anon>&vsn=1.0.0`
- Join (text frame):
```
{"topic":"realtime:taskfold-ios","event":"phx_join","ref":"1","join_ref":"1",
 "payload":{"access_token":"<jwt>","config":{"postgres_changes":[
   {"event":"*","schema":"public","table":"tasks"}, ... ]}}}
```
Tables: tasks, projects, sections, labels, project_collaborators, profiles, focus_sessions, task_comments, task_mentions, task_dependencies. Only focus_sessions carries `"filter":"user_id=eq.<account lowercase>"`.
- Heartbeat every 25 s: `{"topic":"phoenix","event":"heartbeat","payload":{},"ref":"N"}` (N from 2).
- Incoming: `postgres_changes` -> mark `payload.data.table` dirty and trigger a debounced sync (payloads are NOT applied to the cache; they only signal). `phx_reply` ref "1" status "ok" = joined, anything else = refused. `phx_error`/`phx_close` -> reconnect with backoff. Reconnect when token within 90 s of expiry (rejoin with fresh JWT). Each successful join triggers one sync.
- Use a unique topic suffix per client, e.g. `realtime:taskfold-windows`, to avoid colliding semantics (topic is client-chosen; **[UNVERIFIED]** server-side impact, believed none).

---------------------------------------------------------------------
## 7. Field encodings
---------------------------------------------------------------------
### Subtasks / ordering (TaskTree.swift)
Subtasks are rows in `tasks` with `parent_id`, `child_order` (double). Sibling order: child_order ascending (missing last), then created_at string, then lowercased id. Constraints (server): max depth 10 ancestors (error 54000), child must share parent's project and section (server cascades project/section moves to descendants; a project change clears assigned_to on descendants), no cycles (23514), parent must exist (23503). Insert position: midpoint(lower,upper); append = max+1; renumber 1...n when gap < 1e-6. Completing a parent PATCHes all open descendants with the same completed_at; reopening a task reopens completed ancestors. Record ids starting `subtask:` are legacy and not syncable. Project/section ordering uses `order_index` ints via `taskfold_order_organization`.

### Priority
int 1..4; 1 = highest (P1), 4 = default/none. 0/missing treated as 4; clamp 1...4.

### Dates / times / timezone / all-day
- `due_date`: civil day `yyyy-MM-dd` Gregorian (first 10 chars, strict 4-2-2 digits).
- `due_time`: `HH:mm[:ss]`; null = all-day / date-only (floating, no tz).
- `time_zone`: IANA id (fixed-time tasks).
- `scheduled_at`: ISO8601 instant = due_date + due_time interpreted in time_zone; null if any of the three missing. Parse instants with fractional seconds first, then without. `TaskPlanning.fields` recomputes it on every task write (Store.swift:2497); a second client MUST do the same when changing due_date/due_time/time_zone or Mac will see inconsistent values.
- `deadline_date`: civil day. `duration_minutes` 1..10080.
- `completed_at`: ISO8601 instant.

### Completion (`TaskCompletion.toggle`, Models.swift:2513-2555)
Complete: PATCH `{completed:true,completed_at:<ISO now>}` with baseline (incl. task_generation, completion_version). Reopen: PATCH `{completed:false,completed_at:null}`. Headings cannot be completed. If recurring, also POST the successor (insertOnly):
- id = deterministic: `hex = SHA256(utf8("com.taskfold.recurrence.v1|" + parent.lowercased() + "|" + yyyy-MM-dd(next due day)))` lowercase hex, parent = `recurrence_parent_id ?? task.id`; uuid = `hex[0..8]-hex[8..12]-5hex[13..16]-ahex[17..20]-hex[20..32]` (first 32 hex chars; version nibble forced to 5, variant nibble forced to a). This makes two clients completing the same occurrence create the SAME successor (insert-only ignore-duplicates dedupes). A Windows client MUST use this exact derivation.
- successor fields: completed false, completed_at null, completion_version 0, new task_generation, notification_sent_at null, created_at now, comments [], recurrence_parent_id = parent, due_date = next day, deadline_date null, scheduled_at recomputed, reminder_specs re-derived, `source_metadata.taskfold_recurrence_v1 = {action_id: <mutation id lowercase>}` (a prior non-object source_metadata is moved under `taskfold_previous_source_metadata`), recurrence_pattern `count` decremented when >1, `subtasks` key omitted. Child rows of a recurring parent are copied with ids from `successorChildID` (= successorID(parent: key(successorParent)+"/child/"+key(source), day:"child")).

### Recurrence format (Recurrence.swift)
`is_recurring` bool, `recurrence_parent_id` uuid, `recurrence_end_date` date, `recurrence_pattern` jsonb object:
`{type: daily|weekly|monthly|yearly|custom, interval:1..10000, daysOfWeek:[0..6] (0=Sunday), dayOfMonth:1..31, monthOfYear:1..12, weekday:0..6 + weekdayOrdinal in {1..5,-1}, daysOfMonth:[1..31] (monthly only), count:int, endDate:"yyyy-MM-dd", fromCompletion:bool}`. `Recurrence.effective` merges `recurrence_end_date` into endDate. Next-date algorithm: Recurrence.next lines 110-169 (Gregorian; fixed-time series use their time_zone). Preserve unknown keys.

### Reminders
`reminders` text[] legacy. `reminder_specs` jsonb array (<=20); each row has `id` (uuid), `version`, `channels` (subset of local/push/email), `enabled` (default true):
- v1 relative `{anchor:"planned", offset_minutes:+-10080}` or absolute `{at:ISO8601,time_zone}`
- v2 recurring local schedule, v3 interval, v4 time-sensitive wrapper (`schedule_version` + `presentation:"time-sensitive"`), v5 holiday.
Default planned-time reminder id `00000000-0000-4000-8000-000000000001` (relative, offset 0). Default planned time 08:00 when no due_time. Unknown rows/fields MUST be preserved verbatim.

### Labels
Task `labels` holds label ids; legacy name entries may exist (the Mac rebinds names to ids on label rename). Preserve unknown strings.

---------------------------------------------------------------------
## 8. Teams and collaboration
---------------------------------------------------------------------
- Teams live in private schema `taskfold_private`; clients only see them through RPCs/boundary. Team-project tasks cannot be edited with plain PATCH/RPC (`taskfold_patch_task` raises PT409 for team content tasks). The Mac routes them through `taskfold_edit_team_task`, `taskfold_team_task_lifecycle`, `taskfold_complete_team_task(s)`, `taskfold_team_task_batch` using scope objects (account+origin) - **[UNVERIFIED]** internals.
- Personal-project sharing: `project_collaborators` rows (owner invites with status pending; invitee accepts/declines). Access by `has_project_access`. Invitation email edge function `send-invitation-email` **[UNVERIFIED body]**.
- Assignment: `tasks.assigned_to`; `taskfold_assign_task_scoped` for scoped assignment; project change clears assigned_to on descendants; guard trigger enforces assignment rules **[UNVERIFIED details]**.
- Comments/mentions via `taskfold_write_comment` etc.
- Recommendation: v1 Windows client = personal workspace only. Hide or make read-only any project whose boundary entry has `team_id`, and any task in such a project.

---------------------------------------------------------------------
## 9. Rules for a second client (to avoid corrupting Mac/iOS data)
---------------------------------------------------------------------
1. Never send `subtasks`; never send `completion_version`, `ancestor_archived`; never PATCH `task_generation`.
2. Create tasks with insert-only POST (`Prefer: handling=strict,resolution=ignore-duplicates,missing=default,return=representation`, `on_conflict=id`), lowercase uuid id, `task_generation` = your mutation uuid lowercased, `completion_version` 0, and the full default field set above.
3. Edit tasks ONLY via `taskfold_patch_task` with a baseline holding every changed key plus `task_generation` (and `completion_version`, `is_heading`, `completed`, `completed_at` when touching those). Never plain PATCH tasks. Never plain DELETE tasks: use `taskfold_delete_task` with the full last-read row.
4. Mutation ids must be stable across retries (same id -> same task_generation/action id) so lost responses are idempotent. Persist the queue durably before sending; send FIFO; on 408/429/5xx retry with the same payload; on PT409/TASKFOLD_CONFLICT stop, refetch, rebase (max ~4 times), then surface to the user.
5. Recompute `scheduled_at` whenever due_date/due_time/time_zone change; keep `due_time`/`time_zone` null for all-day tasks. Keep reminder_specs consistent (planned-time reminder follows due time).
6. Recurring completion must create the deterministic successor id (section 7). Never generate a random successor id.
7. Preserve unknown JSON fields, unknown `reminder_specs` rows, unknown `source_metadata`/`recurrence_pattern` keys, and big numbers verbatim. Do not rewrite whole rows; send only changed fields.
8. Subtasks: use `parent_id` + `child_order` (midpoint scheme), same project/section as parent, depth <= 10, no cycles. Completing a parent completes open descendants with the same completed_at.
9. Do not write activity tables, task_comments/task_mentions directly, focus_sessions directly, or the private team data. Ordering of projects/sections/views/favorites only via `taskfold_order_organization`.
10. Do not use or imitate view_orders keys you do not understand; do not delete them.
11. Treat boundary `token` changes during a read as "restart read". Honour boundary: ignore rows outside allowed projects.
12. Own session: sign in separately (password or Google PKCE); never share the refresh token; refresh at expires_at-90 s; persist rotated refresh token immediately.
13. Realtime is only a "something changed" signal; always re-read via REST (debounce 250 ms), keep a 60-600 s safety poll.
14. Use a test account against hosted Supabase while developing; don't run destructive tests on the owner's real account.

### Suggested v1 safe subset
Auth (password), read projects/sections/labels/tasks/profiles, create/edit/complete/delete personal tasks (incl. recurrence successor + subtasks if desired), realtime-signalled refresh. Defer: teams, comments, attachments, audio, focus, templates, webhooks/automation, account deletion, view_orders planning keys.

### Not verified (read before relying)
Team RPC internals; `syncConversations`; bodies of taskfold_assign_task_scoped, set_productivity_goals, set_reminder_snooze/automatic_reminder, edit_template, mentions RPCs, project_members; edge function bodies except delete-account; sign-out server call; Supabase dashboard redirect allow-list; RLS policy text for late tables.
