# Task updates and history (design, 2026-12-12)

Owner decision (2026-12-12): "a way to update status of each task, like a comments section or something … and a
history." This note is the design from an opus second opinion, read at main `16106e7`. Queued after the RAM fix, the
reading indicator/pause and the caption-buttons fix. No `Contracts.cs` change.

## What the code has today

- `TaskStore` (`src/TaskApp.Core/TaskStore.cs`) is at schema v6 (`Migrations` + `PRAGMA user_version`, ~129-134).
  Every task write goes through `Save` (~233), which overwrites the row. Tasks are never deleted.
- `tasks.notes` holds only the capture text; `TaskService.SetNotes` (~570) has no UI caller.
- No task detail screen; the owner can't change a due date (only mail does).
- Reflect (`Memory/Reflect.cs`) sees summary, closing action and effort corrections only.
- The inbox cache (`Pipeline/InboxStore.cs`) is deletable, so history must not depend on it.

## Data model (migration v7)

An append-only events table plus one status column (the Ranker needs status fast).

```sql
ALTER TABLE tasks ADD COLUMN progress INTEGER NOT NULL DEFAULT 0; -- 0 none, 1 in progress, 2 waiting; checked in code
CREATE TABLE task_events (
  seq       INTEGER PRIMARY KEY AUTOINCREMENT,
  task_id   TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
  at        TEXT NOT NULL,              -- UTC "o"
  kind      TEXT NOT NULL CHECK (kind IN ('created','source_added','reopened','state','due','snooze','effort','summary','requester','notes','progress','comment')),
  cause     TEXT NOT NULL CHECK (cause IN ('owner','mail','sweep','undo','backfill')),
  source_id TEXT, source_at TEXT,       -- the mail behind it, and when it was received
  old TEXT, new TEXT,                   -- before/after for field changes
  text TEXT                             -- comment body only
);
CREATE INDEX ix_task_events_task ON task_events(task_id, seq);
```

- **Status**: fixed set (none / In progress / Waiting on someone), open tasks only, separate from `TaskState`. Done,
  Dropped and Not mine reset it to none.
- **Written in the same `Atomic` transaction** as the change. `Save(TaskItem)` becomes `Save(TaskItem, Cause)`: it reads
  the stored row, diffs the fields, appends events, saves. (Built as `Save(task, cause, at, sourceId?, sourceAt?)`, the
  diff in `TaskEvent.Diff`; a flag's reopen is one `reopened` line in place of its state change, and a new snooze
  time one `snooze` line in place of a change to snoozed, unless the task was closed.) Removing the old signature makes the compiler find every
  call site. `last_surfaced_at`, `last_touched_at` and contact relinks are not diffed, nor the internal fields
  `asked_at`, `conversation_id` and `model_effort`. Every other field has a kind: `requester` (a reopen replaces it)
  and `notes` (`SetNotes`) included. A state's `old`/`new` is lower case: `new`, `active`, `snoozed`, `done`,
  `dropped`, `not_mine`.
- **Comments** can be deleted (real `DELETE`). The owner's own comments (cause `owner`) can also be edited in place on the task page (`TaskService.EditComment`: same seq, time and place, an owner action); mail-sourced comments and system lines never change. Cut to `CaptureText.NotesLength`.
- **Retention**: forever (~11k rows a year at ~30 carried tasks a day).
- **Search**: All tasks search also matches comment text.
- **The model never reads comments in v1** (reflect, memory, "What Task knows", extraction): they hold opinions about
  colleagues, and a learned memory note would outlive a deleted comment.

## Backfill (v7)

Rebuilt with cause `backfill` (done in v7, `TaskStore.BackfillV7`): `created` at `created_at`, always first (first
source, received time from `asked_at`, none if a flag reopened the task, since that moved `asked_at`); `source_added`
for later sources (no time); `state` at `closed_at`; `reopened` at `flagged_at`; a follow-up at `chased_at`, which
names the newest source when that is the chaser. Not recoverable: past snoozes (only a count), past
due/summary/effort/requester/notes changes, merge times, earlier state changes. When a newer mail came after the last
chaser, the chaser's source can't be told apart, so it shows twice: once among the undated sources and once as an
unnamed follow-up. The view shows "History starts <date>" above backfilled lines.

v8 runs the same backfill again: a build with v7 but no event writes (between PR 1 and PR 2) made or closed tasks
with no history. Its `NOT EXISTS` guard fills only tasks with no events at all, so a backfilled task changed in that
window keeps a gap. Before any schema bump the store copies `task.db` to `task.db.v<old>.bak` (`VACUUM INTO`), so an
`/ALLOWDOWNGRADE=1` install can be rolled back by hand, for about a week after the upgrade.

### Can't be backfilled (known wrong lines)

- `created` may show the wrong received time or mail: `MergeFollowUp` moves `asked_at` back for an older mail, and a
  late older mail is inserted at Count-1 or 0 by `WithSource`, so the first source and `asked_at` may not be the
  first ask.
- Tasks from before v6 can name the wrong chaser: v6 set `newest_source_at = MAX(asked_at, chased_at)`.
- For PR 4: a backfilled `source_added` with null `source_at` is undated; show it without a time.

## Paths that must write events (`TaskService.cs`, line numbers at `16106e7`)

| Line | Path | Event (cause) |
|---|---|---|
| 142 | Body mail merges into a task as a follow-up (its source is already there) | changed fields: `due`, `effort`, … (mail); none if only `ChasedAt` moved |
| 164 (+315, 322) | Follow-up merge; due date, wakes a snoozed task | `source_added`, `due`, `state` (mail) |
| 174 | Late mail attached to a closed task | `source_added` (mail) |
| 197 | New task | `created` (mail) |
| 233 (+225) | Flag reopens a closed task | `reopened` + changed fields (mail) |
| 264 | Subject-only task gets the real ask | `summary`, `due`, `effort` (mail) |
| 483 | Snooze wakes | `state` (sweep) |
| 534 | End-of-day carry-over | `snooze` (sweep) |
| 509–570 via `Act` (645) | Keep, Snooze, Done, Drop, Not mine, SetEffort, SetNotes | (owner) |
| 578, 601 | Undo (Restore, UndoCarryOver) | changed fields (undo), shown as "Undone" |
| 615 | MarkSurfaced | none |
| ContactEditor, ContactResolver | Raw-SQL contact relinks | none |

Risk: a future raw `UPDATE tasks`. A test greps for `UPDATE tasks SET` outside an allow-list.

## UI (per `docs/ui/DESIGN.md`)

- **Now card**: status on the meta line ("Waiting on someone · since Tue"); menu items "Set status" and "Add update…".
- **Task detail page** (from an All tasks row "Details" and the Now menu): three-option status control; one comment
  box with one primary "Add" (Ctrl+Enter); one timeline, newest first. Comments in body text, system lines smaller
  ("Follow-up from Sam · Tue 10:02"), delete icon on comments, mail events link to Open in Outlook.
- Mocks: `detail`, `detailempty`, `detailbackfill`.

## PR split (in order)

1. v7 migration, events table, backfill, store read/append API (~350 lines; opus, high review). Tests: v6 fixture
   migrates, backfill output, foreign keys, newer-schema refusal, cascade.
2. `Save(task, cause)` diff and events on every path above (~500; opus, high). One test per table row, undo, a
   rolled-back transaction leaves no events, the `UPDATE tasks` grep test. Also v8 (the backfill again, for tasks
   from a v7 build without event writes) and the pre-migration `.bak` copy (via `.tmp`, result in the log line).
   `.bak` files older than the current schema, which keep data deleted since, are removed on a later start once they
   are 7 days old and the database passes `quick_check`; one older than `task.db` itself (an earlier, lost database)
   stays. An upgrade skips its copy only if one of that version was made in the last 24 hours and is newer than
   `task.db`; otherwise, beside an existing one, it writes `task.db.v<old>.<yyyyMMddHHmmss>.bak`.
3. Core status and comments: `SetProgress`, `AddComment`, `DeleteComment`, `History(id)`, ranking for Waiting, search
   over comments (~400; opus, medium). `TaskItem` has no `Progress` yet, and `Save`/`Columns` don't write
   `progress`: add it to both, and to `TaskEvent.Diff` (kind `progress`), so Undo (`Restore`) puts status back.
   Built as: `TaskItem.Progress` (`TaskProgress`; history names `none`, `in_progress`, `waiting`); `SetProgress` (open
   tasks only) and `AddComment` go through `Act`, so both count as owner actions; `History(id)` is newest first by
   `seq`. Waiting: score × 0.5, "waiting on someone" in the explanation, no time-based nudge. A mail in the thread
   received after the owner's last action (not Sent) clears Waiting in `MergeFollowUp`, a `progress` line with cause
   `mail`. A stored value out of range reads as none.
4. Ui view models: `TaskDetailViewModel`, Now and All tasks hooks (~450; sonnet, medium). Timeline text with
   `TASK_NOW`, backfill marker.
   The ranker's explanation can read "waiting 3 days · waiting on someone" (days since asked, then the status):
   reword it in the UI (e.g. "asked 3 days ago · Waiting on someone").
   Typed, voice, meeting and screen captures get `created` with cause `mail` (they come through ingest): don't label
   a `created` line "from mail" by its cause; use the task's `SourceKind`.
5. WPF view, Now card text and menu, mocks (~500; sonnet; opus UI review per the UI rule).
   Built as (PR 5): `Now/TaskDetailView` (a screen in `MainWindow`, `Screen.Detail`; Back returns to where it was
   opened from and keeps the All tasks filter), "Details" on All tasks rows (open and done), "Set status" and "Add
   update…" in the Now More menu, and the card meta "Waiting on someone · since Tue" (the day of the newest `progress`
   line). Also fixed from PR 4's review: late saves no longer switch the page to another task, a future time no longer
   reads "Just now", and the nits (retry after a failed load, "That comment was already gone.", "Effort cleared", the
   status kept on Then rows, "asked N days ago" in triage, one-line delete names).
6. Export: Status column (CSV) and updates (Markdown) (~150; sonnet, medium). Formula guard on comment text.
   Built as: CSV gets a `Status` column after `State` ("In progress", "Waiting on someone", empty), no comments. Markdown
   gets a Status column too, and with the "Include updates" box (Export window, on by default, enabled only for
   Markdown, not remembered: no other export option is) a **Updates: <summary>** list under each state's table, newest
   first, status changes and comments only (the detail page's `TaskTimeline` wording, built in `ExportViewModel`, passed
   to `TaskExport.ToMarkdown` as `ExportUpdate` lines). Deleted comments are gone from the store, so they never
   appear. Comment text is Markdown-escaped like every cell. The formula guard was already in `TaskExport.CsvField`, so
   every CSV cell, the new column and any text from mail or the owner, goes through it; tests cover each text column.

## Owner answers (2026-12-12: all as recommended)

1. Should "Waiting on someone" lower a task's rank, and should a new mail in the thread clear it? **Yes to both** (the
   history records that the mail cleared it).
2. Comments in the export? **Yes in Markdown, status only in CSV**, with an "Include updates" box on by default.
3. Delete only, no edit? **Was yes** (append-only keeps the history honest); since 2026-12-18 the owner can edit their own comments inline. System lines stay append-only.
