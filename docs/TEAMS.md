# Teams, team projects, files and audio comments

Facts read from the Mac source (`TasskFold-MacOS`, read only) and what Taskfold for Windows does with them. Nothing here was
checked against the hosted service: every request shape marked "read from Mac source" comes from `Backend.swift`, the Core
command types, the SQL migrations in `supabase/migrations` or the Mac's real-output fixtures (`TaskfoldTests/Fixtures/team-*.json`).

## 1. What a Mac user actually sees today

Three layers decide it. All three must be on before a person sees anything team related.

1. **App switches (Info.plist, shipped values).** `TaskfoldTeamsEnabled = true`, `TaskfoldAudioDraftsEnabled = true`,
   `TaskfoldAudioPublishingEnabled = true`, `TaskfoldTeamAudioPublishingEnabled = false`, `TaskfoldAudioRestorationEnabled = false`,
   and `TaskfoldTaskFilesEnabled` is **absent (false)**. Mirrored on Windows as `TeamFeatureFlags` (`Teams/TeamValues.cs`).
2. **Service switches (hosted, private, default off).** `taskfold_private.team_config.enabled` (organisation setup),
   `team_project_config.native_reads_enabled` (team project reads) and `native_task_edits_enabled` (team task writes) all
   default to `false` in the migrations. The Mac docs (`TEAM_ORGANIZATION.md`) say they stay off until rollout is accepted.
   The boundary reports them as `setup_paused` (= not `enabled`), `native_team_reads_enabled` and, per project, `can_send_tasks`.
3. **Membership.** Only accounts that belong to a team have anything to show.

Consequences, in the Mac UI:

| Surface | Reachable? | How |
| --- | --- | --- |
| Workspace switcher | **None exists.** | There is no team picker. Team projects appear in the ordinary project list when the boundary lists them. |
| Team projects in the sidebar and lists | Yes, when the service has reads on | `TeamWorkspaceCache.filtering` keeps every project the boundary lists. Their tasks show like any other. |
| "Your teams…" | Yes (Settings > Teams), signed in and not local mode | `TeamOrganizationView`: overview, invitations, team detail. With the service off it shows "Teams aren’t available for this account yet." |
| Create, rename, archive team; folders; invite, join, decline, role, remove, leave, delete, ownership transfer | Yes, from the team detail | `taskfold_teams` actions (18). Setup controls hide while setup is paused; leave, remove, revoke, decline, delete, transfer stay possible. |
| Team projects (management) | Yes, team detail > Projects | `TeamProjectManagementView`. The listing is read only for access: `task_writes_enabled` and `can_edit_tasks` are `false` by contract. |
| Project adoption (bring existing projects into a team) | Yes, from the project list | `TeamProjectAdoptionView` with a review step and connection/recording/file policies. |
| Team template library, publish/replace/delete | Yes, team detail > Team templates | `TeamTemplateLibraryView`. |
| Shared workflow runs ("Use shared workflow") | Yes, from the workflow sheet | `TeamWorkflowRunView`. |
| Editing a team task | Yes if the boundary says `can_send_tasks` (role manager/editor, project and team active, setup not paused) | The inspector opens a *team editor draft*; title and notes commit on blur/Return/switch/close/quit (`InspectorTextSave`), other fields at once. Project, labels, repeat, reminders and assignee use their own team editors. Comments, attachments and "Attachment…" are disabled for team tasks. |
| Complete a team task | Yes | Not an ordinary edit: `taskfold_complete_team_task` (`TeamCompletion`), with a review/draft state machine for recurring tasks. |
| Bulk team actions | Yes | `taskfold_team_task_batch`, `taskfold_complete_team_tasks` (`TeamTaskBatch`). "Assign Shared Tasks…", delete selection, planning and label batches. |
| "Move shared task…" | Yes, in the inspector menu; "Recent Shared Task Moves" in the list menu | `taskfold_team_task_move`. |
| Shared drafts | Yes (`RootView` `.sharedDrafts`) | `SharedDraftsView`, `taskfold_copy_team_draft`, `taskfold_retire_team_provisional`. |
| Files on a task ("Shared files…") | **Upload hidden** (`TaskfoldTaskFilesEnabled` absent). Existing stored files can be listed and opened read only. | `task-files` edge function. No delete exists on the Mac either (the Mac doc lists removal as still required). |
| Audio comments | Personal tasks: on (service switches still off). **Team tasks: off** (`TeamAudioPublishingEnabled=false`), restoration off. | `audio-comments` edge function. |
| Activity history | Read-only ledgers, filtered to visible projects | Not team specific; ported separately (`Daily/TaskActivity.cs`). |

So for an ordinary account today: no teams, no team projects, "Your teams…" shows the unavailable message.

## 2. Backend used by each part (read from Mac source)

All RPCs are `POST /rest/v1/rpc/<name>` with the user's bearer token; team RPCs refuse redirects/cookies/caching, 25 s timeout,
bounded responses. Failures: `28000` = sign in again; `PT409` = conflict; `PT503` = setup not enabled; `PT404` missing.

| Name | Body | Used for |
| --- | --- | --- |
| `taskfold_workspace_boundary` | `{}` | `{workspace_boundary_protocol:1, account, token(64 hex), native_team_reads_enabled, setup_paused, projects:[{id,team_id,role,archived,can_send_tasks}], teams:[{id,state,revision,access_revision}], task_types_protocol?, task_type_lifecycle_protocol?, personal_task_types_protocol?}` |
| `taskfold_teams` | `{_action,_body}`; read actions `list`, `invitations`, `get{team_id}`; 15 mutations carry `team_id, request_id, issued_at, revision` | Organisation (migration `20261024021629_team_organization.sql`) |
| `taskfold_team_projects` | `{_action,_body}`; `list{team_id,limit,after}`, `get{team_id,project_id}`, `review_structure`, `review_hierarchy`, and commands `create, settings, rename, archive, unarchive, move, create_subproject, set_access, reset_access` | Project management |
| `taskfold_team_project_adoption` | `{operation: inspect/review/adopt, body}` | Adoption |
| `taskfold_edit_team_task` | `{_body:{team_id,project_id,task_id,request_id,task_generation,base,changes[,task_types_protocol]}}` -> `{protocol:1,account,team_id,project_id,request_id,task_generation,replayed,task}` | Field edits (**built on Windows**) |
| `taskfold_team_task_lifecycle` | `{_action: create/delete/restore, _body:{team_id,project_id,task_id,request_id,task_generation,record[,restore_from,parent_generation,task_type_lifecycle_protocol]}}` -> `{protocol,operation,account,team_id,project_id,task_id,request_id,task_generation,replayed,unavailable,task}` | Create, delete, restore (**built**) |
| `taskfold_team_task_recipients` | `{_team_id,_project_id}` | Assignee choices for team tasks |
| `taskfold_team_task_move` | `{_operation,_body}` | "Move shared task…" |
| `taskfold_complete_team_task` | `{_action: complete/undo,_body}` | Completion |
| `taskfold_review_team_completion`, `taskfold_cancel_team_completion` | `{_action,_body}` | Completion review and cancel |
| `taskfold_complete_team_tasks`, `taskfold_team_task_batch`, `taskfold_review_team_completion_batch`, `taskfold_cancel_team_completion_batch` | `{_action|_operation,_body}` | Batches (delete, restore, edit, complete, undo_complete) |
| `taskfold_copy_team_draft`, `taskfold_retire_team_provisional` | `{_body,_commit,_cancel}`, `{_body}` | Shared drafts |
| `taskfold_team_templates` | `{_operation,_body}` | Library page/detail/publish/replace/delete |
| `taskfold_team_workflow_run` | `{_body}` | Shared workflow run |
| `task-files` (edge function) | JSON, see `Cloud/TaskFiles.cs` and `Teams/TaskFileUpload.cs` | Files |
| `audio-comments` (edge function, `?action=list/page/download/remove/publish/resolve/review`) | see `Teams/AudioComments.cs` | Audio |

The real-output fixtures for the boundary, task edit and task lifecycle are copied to `tests/Taskfold.Core.Tests/Teams/Fixtures`
and the Windows request builders are asserted byte-equal to the Mac's captured SQL bodies.

## 3. What Windows did before this work

`WorkspaceBoundary` was read on every sync. Team projects (entries with `team_id`) and their tasks, sections and collaborators were
**filtered out** of the local snapshot after each read (never deleted on the server); writes touching a team project stayed queued
and were never sent; "Attachments" and "Team workspaces" were marked not available.

## 4. What Windows does now

Built and tested (Core `Teams/`, `Sync/`):

- **Team projects are visible**, with their tasks, exactly like the Mac: `WorkspaceBoundary.Filter` keeps every project the boundary lists.
  With the service defaults the list is empty, so a normal account sees no change. There is no switcher, as on the Mac.
- **Boundary validation** (Mac rules): protocol 1, account, 64-hex token, team roles (manager/editor/viewer) or personal roles
  (owner/collaborator), no duplicate project, every project's team is listed, a team that sends tasks is active and not read only
  (`can_send_tasks` is never true for a viewer, an archived project or while setup is paused).
- **Access rules** (`TeamWorkspaceAccess`): role decides, never the creator; `CanEditTasks` = Teams switch on, `can_send_tasks`, project
  not archived, team active, role manager or editor; `ReadOnlyReason` for the UI; `CanSend` for the queue (a scoped write needs the same
  account, origin, team and project; an unscoped write must not touch a team project); a project stays a team project while a team write
  for it is queued even after access is lost.
- **Team task edits and lifecycle** (`TeamTaskEditScope`): the scope (account, origin, team, project) is captured when the edit is queued
  and stored in the mutation (`teamTaskScope`, as on the Mac); field edits go to `taskfold_edit_team_task`, create and delete to
  `taskfold_team_task_lifecycle`, with the Mac's validation (allowed columns, ids, labels <= 256, reminders <= 20, 128 KB body, repeat-rule
  cohort, headings need the capability protocols) and reply confirmation (same account, team, project, nonce and generation, creator
  retained, a replay may carry someone else's newer values). A retry reuses the same `request_id`. `SyncEngine.CommitAsync` scopes team
  writes itself and refuses (returns false, `Refusal` text, toast) a write a viewer, archived project or paused team does not allow, a
  completion (see below), a project move and fields that need their own team action.
- **Inspector save rule**: `InspectorTextSave.DefersAutosave` (team title/notes commit on blur) is ported and tested. It is not yet called
  from the detail inspector, which another agent is editing (see section 5).
- **Files** (`Teams/TaskFileUpload.cs`, `Views/Detail/TaskAttachmentsPanel.cs`): list, open, save a copy, picker and drag-in, status, Stop and retry,
  encrypted upload journal; upload is off by default like the Mac (`TeamFeatureFlags.TaskFilesEnabled`); no delete (none on the Mac).
- **Audio comments** (`Teams/Audio*.cs`, `Views/Detail/AudioCommentsPanel.cs`): validation, draft state machine, publication and journal, the
  `audio-comments` client, playback and recording behind `IAudioPlayer`/`IAudioRecorder`. Team-task audio publishing stays hidden (Mac: off).

## 5. Shared task actions, reviews and what is still not built

Built since the first pass (Core `Teams/`, `Sync/SyncEngine*.cs`; views in `Views/Teams`):

- **Completion and batch routing.** `SyncEngine.CommitAsync` turns a shared completion into a `TeamCompletion` header and a shared selection into a
  `TeamTaskBatch` header (delete, restore, edit, complete); each is sent by its own RPC, acknowledged, and reversible with team-aware Undo.
- **Reviewed selections.** `SyncEngine.TeamSelection.cs` freezes a selection (`CaptureSharedSelection`: one team, 1 to 100 tasks, all editable) and saves
  it as one batch (`SavePlanningSelectionAsync`, `SaveCompletionSelectionAsync`) after the review sheets. Commands: Task menu, palette and row and board
  context menus: "Assign shared tasks…" (`bulk.assign`, the assignee picker over only the people who can edit every selected project,
  `IntersectingRecipientsService`), "Complete shared tasks…", "Delete shared tasks…", "Edit deadlines…" and "Edit estimates…". Edit deadlines and estimates
  open the planning review for shared tasks instead of saving directly. The inspector's Delete uses the same path as the list (`DeleteOrReviewAsync`).
- **Multi-patch rule** (the Mac's `TeamTaskBatch.preparing`): two or more plain edits where any is a shared task are refused whole
  (`TeamQueue.HasUnreviewedPatch`); reviewed selections are headers and are not affected.
- **Completion review bound to the live engine.** `TeamReviewBinding` sets `TeamCompletionReviewServices.Bound` to `EngineTeamCompletionReviewHost` when the
  cloud engine opens (`AppHost.OpenCloudAsync`), clears it when the engine closes, and opens the sheet once per saved command when a sync run holds a review.
  "Review saved team changes…" (File menu, palette) opens it again. A self test drives it over a real `SyncEngine` with a fake batch service.
- **Non-completion batch conflicts.** A saved edit, delete or restore selection the service refuses is held, not resent (`PendingBatchConflict`).
  `TeamBatchConflictReviewView` offers Retry saved selection, Keep synced tasks (saves the selection to the draft shelf first) and Later.
- **Batch recovery drafts.** `TeamBatchRecoveryDraft` and `TeamBatchRecoveryVault` (`TeamCommandVault`, up to 20) keep a recorded group's later edits and
  comment drafts, or a refused selection, on this device. The group sheet shows "Keep edits as draft" only when a recorded group has later edits
  (`KeepGroupDraftAsync`); a single completion parks its edited next task (`KeepSingleDraftAsync`). Windows draft contents are a simplified port: text and
  rows are kept and readable, but there is no "copy into a new task" step for batch drafts yet (single-task drafts keep it, in Backups and restore).
- Per-field team editors (labels, reminders, repeat, assignee), `TeamTaskRecipients`, "Move shared task…", organisation, project management, adoption, the
  template library, shared workflow runs and saved team drafts are built (see PARITY).

Still not built:

| Mac feature | Status on Windows |
| --- | --- |
| "Unsent task edits" (`TaskEditorRecovery`, Backups) | Not built. It needs the editor-session journal and the Backups screens; no half-version is exposed. |
| Browsing batch recovery drafts | Drafts are saved on the shelf; a list screen like Saved team drafts is not built. |
| Inspector save rule | `InspectorTextSave.DefersAutosave` is ported and tested but not called from the inspector. |
| Historical custody (`knownTeams` / `knownTasks` persisted, quarantine, access fence on disk) | Partly: queued scoped writes keep their project a team project; the persisted history is not ported. |
| Audio recovery for team selections (`TeamAudioRestoreSelectionRecoveryView`) | Not built (team audio publishing is off, as on the Mac). |

Request shapes that are inferred, not read from Mac source: none were invented for what is built. Nothing here was run against the hosted service.
