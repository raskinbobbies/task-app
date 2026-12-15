# Core: tasks, ingest, ranking

Code: `src/TaskApp.Core` (`TaskItem.cs`, `TaskStore.cs`, `TaskService.cs`, `Ranker.cs`).

## States

| State | Meaning | Gets there by |
|---|---|---|
| `New` | Waiting for morning triage | Ingest |
| `Active` | In the ranked list (Now card) | Keep; a snooze running out; a chaser or a closer due date (below) |
| `Snoozed` | Hidden until `SnoozedUntil` | Snooze (a time; `NextMorning()`: `MorningHour` local today if it hasn't passed, else tomorrow, used by the Now card and end-of-day carry-over; or `TomorrowMorning()`: always the next calendar day, used by triage's "Snooze till tomorrow") |
| `Done` | Finished, `ClosedAt` set | Done |
| `Dropped` | Not doing it, `ClosedAt` set | Drop, or "not mine" (also sets `NotMine`) |

Snoozes wake lazily: every ranked query (`Now`, `RankActive`, `EndOfDay`) first moves expired snoozes to `Active`.

## Ingest rules

`TaskService.Ingest(message, ask)` returns what happened (`IngestOutcome`):

1. A source id already stored → `AlreadySeen`, nothing changes.
2. `IsAsk == false` → `NotAnAsk`. `Confidence < MinConfidence` (default 0.6) → `LowConfidence`. Both are
   **ignored, not parked**: morning triage is already the human filter, and parking would let noise pile up
   unseen. Raise recall by lowering `MinConfidence`.
3. Any task in the same conversation was marked "not mine" → `NotMine`, ignored.
4. An open task (`New`/`Active`/`Snoozed`) in the same conversation → `Updated`: the source id is added; `AskedAt`
   becomes the earliest received time seen; the due date moves only if the new one is earlier (or there was none);
   unknown effort is filled; summary and requester stay. A message received after the owner's last action is a
   **chaser**: it sets `ChasedAt`, which nudges the task (below). A chaser or a closer due date wakes a snoozed task.
   A message **older than the task's newest source** (`NewestSourceAt`; it arrived late, e.g. from the late sweep or
   "Read older mail") is recorded but never raises urgency: it doesn't change an existing due date, chase, wake a
   snoozed task or replace the summary. It still fills what is unknown (a missing due date, effort or requester,
   possibly resolving a contact) and moves `AskedAt` back to its time (the ask was made then; this can raise the
   "waiting N days" rank). Its id goes in just before the newest one, so the **newest source id is always last**
   (the order before it isn't strictly by time). A flag on it reopens a closed task without taking its ask.
   Tasks from before `NewestSourceAt` existed (schema v6) got `max(AskedAt, ChasedAt)`: Core has no received times
   by source id, so a non-chaser follow-up isn't counted and such a task may treat a late mail as newer, which is
   the old behaviour, never worse.
5. No open task, but a done/dropped one closed at or after this message's received time → `AttachedToClosed`: the
   message was part of what the owner closed and was just ingested late, so its source id is attached and nothing
   reopens.
6. Otherwise (no conversation id, a new conversation, or a message newer than every close) → `Created` as `New`.
   When the conversation already has a closed `Done` owed task (and no open owed task), the new task's
   `FollowsTaskId` links to the newest closed `Done` owed task of that conversation (dropped tasks do not link: the
   owner chose not to do them rather than having finished them). While the owner has not acted on it
   (`!OwnerHasActed`), it counts as "asked again" (`TaskItem.AskedAgain`): same badge, tab membership and nudge boost
   as a chaser.

Changed: 2026-12-15: a rule 6 ask after a closed `Done` owed task on the same conversation now sets `FollowsTaskId`
to the newest closed `Done` owed task, counts as `AskedAgain` until the owner acts on it, and starts its timeline with
the earlier task's history folded. Before, it was created with no link to the closed task.

**Owner-flagged mail** (`Ingest(message, result, ownerFlagged: true)`, from the pipeline) always ends as an open
task. Where the rules above would leave a closed task closed, it is reopened instead (`Reopened`): rule 1 when the
stored task is done or dropped, rule 3 (unless the conversation also has an open task, which is updated as in rule
4), and rule 5. A reopened task is `Active`, with `ClosedAt` and `NotMine` cleared and `FlaggedAt` set; it is nudged
and reads "Flagged again" until the owner's next action on it.

Changed: 2026-12-10: flagging the mail of a done, dropped or "not mine" task reopens it. Before, the flag was
ignored (`AlreadySeen`, `NotMine`, `AttachedToClosed`), against "a flagged message always becomes a task".

Changed: 2026-12-10: when the flagged mail is a new message in the conversation (rules 3 and 5), the reopened task
takes that message's ask: `Summary`, `Requester` (the old one if the ask has none), `DueAt`, `Effort` (the old one
if unknown) and `AskedAt`. Before, only the source id was added, so the task still showed the ask the owner had
closed. A flag on the same message as before (rule 1) changes none of these.

`Ingest(message, ExtractionResult)` applies these rules to every ask in a `Completed` result, in one transaction
(other statuses throw: retrying and failures belong to the pipeline). With several asks in one message (a Teams
digest), ask *i* is stored under key `SourceId` (i = 0) or `SourceId#i`, and none of them merges by conversation, since
the message's conversation id would lump unrelated asks together. Keys are positional, so a re-extraction that
reorders asks can mis-dedupe; the pipeline should not re-extract a completed message. An ask with its own id
(`SourceId#n`, the extractor's per-chat id for a digest) is stored under that id instead, so re-reading a digest (a
re-flag) finds each chat's task whichever other chats had asks this time.

**Subject-only tasks.** A flagged mail whose body Outlook withholds becomes a task from its subject alone (and one
the model can't read, though that one is never read again). When the body is read later, the pipeline ingests it with
`bodyOfSubjectTask`: the task (still `New`, only this source, no due date, effort or notes, untouched by the owner)
takes the real ask: `Updated`, with its summary, requester, due date and effort. If the subject task had merged into
its conversation's open task, the ask merges into that task as a follow-up (rule 4). A task the owner edited or acted
on stays as it is, and one they closed stays closed: the body's read is not a new flag. A digest's chat asks are keyed
`SourceId#chat`, so for a flagged digest whose body was withheld the subject task stays beside them (rare: digests are
seldom flagged, and Outlook seldom withholds only their bodies).

Changed: 2026-12-10 (#49): asks with their own `SourceId#n` id are keyed by it (before, they were rejected as having a
different source id), and a subject-only task takes the real ask when the body is read (before, `AlreadySeen`). A
result whose one ask is a digest chat (`SourceId#n`) no longer merges by conversation.

Requester is the extractor's `Requester`, else the message's `From`. Summary is the extractor's, else the subject.

**Contacts.** A task that takes an ask (created, reopened with a new message's ask, or a subject task taking the
body's ask) gets `ContactId` from `ContactResolver`, in the ingest transaction; an ask with no requester keeps the
task's contact, and merges by conversation keep theirs (unless the merge fills a missing requester). A task taking a
new ask keeps its contact while that contact still holds the name and address. The rules are `CONTACTS-PROFILE.md` "Identity resolution";
here is how they meet the code:

- The requester is the sender when the ask names nobody, or names the sender (same normalised name). Only then, and
  only for `Email`, is `From`/`FromAddress` used as an address (rule 2), and `RequesterAddress` is that address.
- Own captures (`ManualCapture`, `Meeting`, `Voice`) go by the ask's requester only, not the `From` fallback; none,
  or `"Me"` (`ContactResolver.Self`, what typed captures carry), means no contact. Screen captures use the name only.
- A name that is a mail address, or a sender name with a "(…)" suffix, is never stored as a name key; such a sender
  never joins an existing contact and is matched on its address only.
- The owner contact is made by `TaskService.StartContacts()` (the app calls it in the background at start; the first
  ingest otherwise) from `CoreOptions.OwnerName`, `OwnerAliases` and `OwnerAddresses` (the app
  maps them from settings, `CoreSettings`) and its owner keys follow settings edits.
- In the same call, once per database, existing tasks' requesters (grouped by normalised name, oldest spelling first)
  go through rules 1, 3 and 4. The meta row `contacts_backfilled_at` is written in the same transaction, so a contact
  deleted later is never re-created.
- Ingest never fails because of contacts: resolution runs in a savepoint; an error undoes only its writes, leaves
  `ContactId` null and logs the exception type. Logs carry counts and types only, never names or addresses.
- The owner's operations (suggestions, merge with in-memory undo, split, not the same, key edits, rename, shared,
  delete) are `ContactEditor`, each one `Atomic`. A start-up backfill that fails waits for the next start; one whose
  transaction rolled back runs again on the next ingest.

Changed: 2026-12-11: ingest resolves the requester to a contact and stores the sender's address (contacts PR 3).
Before, only the requester text was stored.

**Captures keep their text.** For a message the owner captured (`ManualCapture`, `Meeting`, `Voice`,
`ScreenCapture`) the whole body is stored as the task's `Notes` at ingest (cut at 6000 characters with "… (cut)"),
unless it says no more than the summary; a one-line screen capture keeps only its "[Screen: …]" line. Mail and Teams
digests are not copied. The capture sinks pick the summary with `CaptureText`: the first line that isn't blank, a
greeting ("Hi Alex,") or, for pasted text, a header (From/To/Cc/Sent/Subject, or a chat sender line), without a
leading bullet or greeting, cut to 80 characters. Captures get no due date (there is no due-phrase resolver in Core;
that lives in Extraction).

**Meeting captures never merge.** Each thing added at the meeting prompt is its own task. They all carry the meeting
id as `ConversationId` (for `HasMeetingTask`), but rules 3 to 5 are skipped for `SourceKind.Meeting`.

`UndoCarryOver(before)` undoes an end-of-day carry-over only for tasks the sweep still holds (snoozed, `CarriedOverTo`
equal to `SnoozedUntil`); a task done, moved or woken since is left alone.

## Ranking

All day counts are **local calendar days** (`TimeProvider.LocalTimeZone`), so "due tomorrow" means tomorrow's date.

A date-only deadline ("by Friday") is 23:59:59 local time on that day, with that day's local offset
(`DueDate.EndOfDay`), so it reads "Due today" all of that day and "Overdue" from local midnight.

```
score = (10 + due + waiting + nudge) × requesterWeight × effortFactor × status
```

| Term | Value |
|---|---|
| `due` | overdue 60 · today 50 · tomorrow 40 · in 2–3 days 25 · in 4–7 days 10 · later or none 0 |
| `waiting` | 3 × days since asked, capped at 10 days (30) |
| `nudge` | 15 when nudged (below) |
| `requesterWeight` | the `weight` of the task's contact; 1 when unset or the task has no contact |
| `effortFactor` | normal: Quick 1.1, Medium 1, Large 0.9, Unknown 1 · energy low: Quick 2, Medium 1, Large 0.5, Unknown 0.8 |
| `status` | 0.5 when the owner set "Waiting on someone" (`TaskProgress.Waiting`), else 1 |

`effortFactor` uses the owner's correction when there is one (`SetEffort`: Quick, Medium or Large).

Order: score descending, then older `AskedAt`, then id (stable).

Explanation, joined with ` · `: due text (`Overdue 2 days`, `Due today`, `Due tomorrow`, `Due in 5 days`), then
`from Sam` or `from Sam (×2)` when the weight isn't 1 (the contact's display name; the
requester text when there is no contact or the contact is shared), then `asked today` / `waiting 3 days`, then `waiting on someone` for that status, then `you replied today` / `yesterday` / `3 days ago` while the offer to close on a reply shows (switch on, `TaskItem.ReplyOffered`; named, never scored), then `quick win` when
energy is low and the task is Quick. Example: `Due tomorrow · from Sam (×2) · waiting 3 days`.

Changed: 2026-12-11: the weight comes from the task's contact (name-keyed `RequesterWeights` is gone), and the
explanation and `NudgeText` use the contact's display name. A shared contact still gives the weight, but both lines
name the requester.

## Plan my day (F8)

`DayPlanner` (pure, no clock, no model) fits the ranked active tasks into the free gaps between today's meetings.
A suggestion: it writes nothing to the calendar and changes no task.

- **Window:** from now (rounded up to 5 minutes) to the working-day end, which is the end-of-day setting (17:30 by default).
  Past it, nothing is placed and every task is "Won't fit today".
- **Effort minutes:** Quick 5, Medium 30, Large 90 (`DayPlanner.QuickMinutes` etc.); no estimate counts as Medium.
- **Order:** tasks due by the end of the local day (overdue included) first, then the rest, each group in the ranker's
  order. A task takes the first gap it fits in, so a short task can fill an early gap that a longer, higher-ranked one
  didn't fit. A task that fits nowhere is listed under "Won't fit today".
- **Busy:** accepted, organised, tentative, not-yet-answered and out-of-office meetings, and solo blocks (appointments with
  nobody invited: focus time, lunch) unless shown as Free. Not busy: Free and Working elsewhere, declined, cancelled,
  all-day, empty. (Outlook's read already leaves out all-day, declined and cancelled items.) Overlapping and back-to-back
  meetings make one busy stretch; a meeting under way holds the plan back until it ends. Times are absolute instants, so
  a DST change inside the day needs no special case.
- **No calendar** (Outlook not connected, read refused or stalled for 10 s): the screen says so (and to open Outlook) and plans
  as if there were no meetings.
- **Reads:** it reads the active tasks through the ranker, which also wakes snoozes that have run out, as Now does. That is the only
  change opening it can make; it writes nothing to the calendar.
- **"Won't fit today"** shows the first five (due-today tasks first, then ranker order) and "and N more".

Known limit: there is no start of the working day (opened at 06:30 it plans from 06:35; only the end is a setting).

## Resurfacing

An `Active` task is nudged when its `LastTouchedAt` is at least `NudgeAfterDays` (default 3) calendar days ago,
when someone asked again after it (`TaskItem.AskedAgain`: a chaser arrived after `LastTouchedAt`, or a new ask
following a closed `Done` task on the same thread hasn't been acted on yet), or when a flag reopened it after it
(`FlaggedAt > LastTouchedAt`, `NudgeText` "Flagged again"). A task waiting on someone gets no time-based nudge; a
chaser, ask after Done, or flag still nudges it. It gets the +15 above and `NudgeText`: `Sam asked 3 days
ago`, or `Sam asked again today` for a chaser or untouched ask after Done (`Asked …` with no requester). Owner actions
(keep, snooze, done, drop, not mine, notes, an effort correction, a status, a comment) set `LastTouchedAt`
(a comment on a closed task too); follow-up messages and `MarkSurfaced` (the UI
showing it) don't.

Changed: 2026-12-15: `TaskItem.AskedAgain` unifies chasers (`ChasedSinceTouched`) and untouched rule 6 asks after Done
(`FollowsTaskId != null && !OwnerHasActed`) for ranking, nudge wording, the "Asked again" tab and the badge.

### Waiting tasks (F7, `CoreOptions.TrackWaiting` on)

Tasks the owner is waiting on (`Direction` Waiting) never enter the ranking above. They compete for Now only while a
chase is due: `Active`, not answered (`Ranker.Answered`: `AnsweredAt` is newer than the owner's last action, as for
`ReplyOffered`, so Still waiting, Not yet or any action on a reply brings the chase back), and the local day of `ChaseAt` is today or past (`Ranker.ChaseDue`), and
fewer than 3 unanswered comebacks (`Chases` < `Ranker.MaxNowChases`).

```
score = 10 + 3 × days past chase_at (capped at 10) + due      (0 when not competing)
```

`due` is the table above; contact weight, effort, age and the status factor don't apply. `Now` takes the owner's top
three plus the best-scoring due waiting task, orders them by score and keeps three: at most one waiting task
(`Ranker.MaxWaitingInNow`) in the Now card and the next two. `RankWaiting()` is the "Waiting on" list (active waiting
tasks by `ChaseAt`), `WaitingDue()` the ones that may take a slot. Explanation: `Waiting on Sam · asked 4 days ago ·
due Friday` (`overdue 2 days`, `due today`, `due tomorrow`, `due Friday` within a week, else `due 24 Dec`; once
the comebacks are used up `No reply in 9 days` replaces the asked part). Nudge line while a chase is due: `No reply
from Sam · asked 3 days ago`. `StillWaiting(id)` moves `ChaseAt` 2 working days on from now and adds one to `Chases`;
a newer sent mail to the same person (a manual chase) sets `ChaseAt` as for a new task and puts `Chases` back to 0.
Comebacks advance by themselves (`AdvanceComebacks`, run by `Now`, `RankWaiting` and `WaitingDue`): a task that may take
a slot and was shown (`LastSurfacedAt`) on a day its chase was due counts one comeback when a later calendar day
begins, `Chases` + 1 and `ChaseAt` 2 working days on from then (a sweep, not an owner action). After the third it is out
of the slots and stays quietly in the list. With the option off none of this runs: `Now`, `RankActive` and the explanation are as before.

## Queries

- `Now(energyLow)` → top active task + next 2.
- `RankActive(energyLow)` → all active tasks, ranked; `RankActive(contactId, energyLow)` → one contact's.
- `ActiveTasksByContact()` → contacts with active tasks and how many, most first; each count is what
  `RankActive(contactId)` lists, and each contact's first address. Wakes any snooze that has run out first.
- `SetContactWeight(contactId, weight)` → the filter's weight chips; 1 is stored as unset, and the contact becomes
  confirmed.
- `TriageQueue()` → `New` tasks, oldest ask first.
- `EndOfDay()` → active tasks still open (ranked); `CarryOverToTomorrow()` snoozes them all to tomorrow morning.
  `DoneToday()` lists what was finished today.
- `CarriedOverToMorning()` → the tasks waiting for the next morning that `CarryOverToTomorrow()` moved there (their
  `CarriedOverTo` equals `SnoozedUntil`), not tasks the owner snoozed to the same morning. Keep, snooze, done, drop,
  not mine, a wake and a chaser clear `CarriedOverTo`; Undo (`Restore`) puts it back.
- `HasAnyTask()` → the store has ever held a task (`TaskStore.Any()`, an `EXISTS` query).

Changed: 2026-12-10 (#20): added `CarriedOverToMorning()` and `TaskStore.Any()`, backed by schema v2.

## Concurrency

Every public `TaskService` operation runs inside `TaskStore.Atomic`: the store lock plus one SQLite transaction, so
the background pipeline and the UI can't interleave a read-modify-save (no lost updates, no reopening a task the
owner just closed). Nested calls join the outer transaction.

## Settings

`CoreOptions.Validate()` runs when the service is built and whenever `Options` is set: `MinConfidence` 0–1,
`NudgeAfterDays` ≥ 0 (0 turns time-based nudges off), `MorningHour` 0–23. A contact's weight must be above 0 (`ContactStore`).

## Store

SQLite via `Microsoft.Data.Sqlite`, one file (`TaskStore.Open(path)`) or `TaskStore.InMemory()` for tests. Schema
version is `PRAGMA user_version`; migrations are an ordered list in `TaskStore`, each run in a transaction that
fails if `PRAGMA foreign_key_check` finds a broken reference. Foreign keys are switched off before migrating (the bundled
SQLite starts with them on) and on after it, so a table-rebuild migration can't cascade-delete `task_sources`. A file
with a newer version than the app knows is refused. Times are stored as UTC ISO 8601 text (they compare correctly as strings) and read back as UTC; convert to
`TimeProvider.LocalTimeZone` for display.

Contacts live in the same file (design: `CONTACTS-PROFILE.md`). `ContactStore` (`Contacts/`) shares the `TaskStore`
connection, so `TaskStore.Atomic` covers a task and its contact together. Keys are matched on a normalised form
(`ContactKeys`), always in Unicode form KC: an address loses a "mailto:" or "smtp:" prefix and is trimmed and
lower-cased, and anything but a plain x@y is refused; a name or alias is case-folded, has its spaces collapsed and a
trailing "(Contoso)" suffix dropped, and "Lee, Sam" becomes "sam lee". One contact holds an address or alias; several
may hold a name. At most one contact is the owner. Deleting a contact deletes its keys and "not the same person"
pairs and clears `tasks.contact_id`; the requester text stays. Saving a task with an unknown `ContactId` stores null.
The meta row `contact_keys_norm` (1) names the normalising rules the stored keys were made with.

Work memory is in the same file too (`MemoryStore`, `Memory/`; design: `CONTACTS-PROFILE.md`, "Work memory"). The
"What Task knows" page calls it. Notes with one key are one note. A key is the kind, the contact (person notes) and the topic or name as
lower-case words without stop words or a plural "s" (kept on words ending "ss", "us" or "is"); a role has none. Code
writes every sentence, and works out the effort and counts from the evidence when the note is read. `Refresh()`
recomputes the effort facts, then forgets learned notes that have no evidence, have faded (strength halves every 60
days; under 0.15) or are the weakest over 60. Pinned and owner notes are left alone; the owner can have 40. There are
at most 10 effort facts. `Reset()` deletes every learned and code note, pinned ones too, and keeps the owner's unless
asked. The meta row `memory_keys_norm` (1) names the word rules the stored keys were made with.
`List()` leaves out a note that shares more than half of each one's tasks with a stronger one; `All()` has every note.
Deleting a contact deletes its person notes. The log gets counts only.

Changed: 2026-12-10 (#20): schema v2 adds `tasks.carried_over_to` (TEXT, nullable: the morning an end-of-day carry-over
snoozed the task to, `TaskItem.CarriedOverTo`) with one `ALTER TABLE ... ADD COLUMN`. Rollback: once a file is v2, an
older build refuses it as newer, falls back to the in-memory store ("Nothing will be saved this session") and can't
open the real task list. Roll forward instead, or restore a v1 copy of `task.db`.

Changed: 2026-12-10: schema v3 adds `tasks.flagged_at` (TEXT, nullable, `TaskItem.FlaggedAt`) with one
`ALTER TABLE ... ADD COLUMN`. Rollback is as for v2: an older build refuses a v3 file.

Changed: 2026-12-11: schema v4 adds `contacts`, `contact_keys`, `contact_not_same`, `meta` and `tasks.contact_id`,
`requester_address`, `owner_snoozes`, `model_effort`, all in one migration. Nothing fills them yet. The work profile's
tables are not in it; they come in a later migration. Rollback is as for v2: an older build refuses a v4 file.

Changed: 2026-12-11: `owner_snoozes` and `model_effort` are filled. `Snooze` (and so both "tomorrow" snoozes) adds one;
carry-over doesn't. `SetEffort` (open tasks only) keeps the model's value on the first correction; picking that value
again clears it. `Restore` puts both back, and the corrected effort, unless a new ask changed the summary since. A flag
that reopens a task with a new ask clears `model_effort`.

Changed: 2026-12-11: schema v5 adds `memory`, `memory_evidence`, `memory_tombstones` and `memory_state` (one row), all
in one migration. Rollback is as for v2: an older build refuses a v5 file.
