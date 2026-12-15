# Sent Items: close on reply and waiting on others

Design note and PR plan for feature-queue items F6 and F7 (`docs/PLAN.md`, "Feature queue (approved 2026-12-11)"),
2026-12-12. Docs only: nothing here is built yet. Hard rules from `docs/PLAN.md` apply throughout.

Changed: 2026-12-13 (S2): close on reply built and registered, behind the Settings switch (see the S2 row). The F6
migration took **v9**, not v6: v6 to v8 were taken by other features before it, so F7's migration is v10 or later, and
every "v6" and "v7" below means "the next free number" (the SQL is the same).

Changed (2026-12-13, owner): F7 "Waiting on others" is released and **on by default**. `WaitingSwitch.Released` is true, so Settings' "Track what I ask others" and the waiting screens show for everyone; the `TASK_SHOW_WAITING` test override is gone (it only mattered while the switch was hidden; a UI test that still sets it is harmless). `AppSettings.TrackWaiting` now defaults to true. A stored `false` could only have been the old default (the switch was hidden), so `AppSettings.WaitingDefaultApplied` marks files the on-by-default has been applied to: a file without it gets tracking on once at load (`CoreSettings.WithWaitingDefault`, saved at once like the reply-switch time), and after that the file's value, from the switch or a hand edit, is the owner's choice. Tracking still needs an address (Settings > You): with none, nothing is tracked and nothing is judged by an address (`CoreSettings.WaitingOn`); the You-tab and Now line says "Add your address to skip CC-only mail and to track what you ask others." and the switch note says to add it first. Removing the last address no longer writes `TrackWaiting=false` (the owner didn't choose that): the switch shows off while no address is left and is on again when one is added. **First start with tracking really on:** the Sent source starts over once (`SentReplies` `startWaitingAtNow`), so its first read is from now and not from the old build's last poll, which could be weeks back. It is due when tracking is on at start (switch on, address set) and `AppSettings.WaitingStartedOver` isn't set (`CoreSettings.WaitingNeedsStart`); the app sets the marker once the start-over has been made. With no address at the update the start stays pending: it is made at the first start with an address (added in a session or later), so mail sent before that is never read. A failed start-over is retried by the next poll, which reads nothing. A file without `WaitingDefaultApplied` that turns up later (an old backup, a copy from another PC) turns tracking on again, once. The header menu's "All tasks" now always shows: All tasks is the list of every open task with history search and the contact filter, not only waiting rows, and "Then" reaches it only with an owed task behind the card.
Changed: 2026-12-13 (S1): `OutlookSentSource` built, unguarded, not yet registered in the app (see the S1 row).

Changed: 2026-12-12 (C1, #81): `SourceKind.Sent` = 6 and `ExtractedAsk.AskedOf` landed.

Changed: 2026-12-12 (opus second opinion on #76): the Sent read is a `PipelineSource` (it was a side loop that got no
watermark or sweep), the Contracts change comes first, owner replies are kept in a table so a reply sent before its
task exists still counts, flagged sent mail is routed, the eval is resized, and the PR plan and owner questions are
redone.

- **F6. Close on reply.** When the owner replies on a thread that has an open task, Task offers Done ("You replied to
  Sam · Done?"). It never closes a task by itself.
- **F7. Waiting on others.** Asks the owner made, read from Sent Items, become "waiting" tasks that come back when
  nobody replies, and offer to close when the person replies.

F6 needs only unguarded Outlook members and no model, so it works even when the Object Model Guard refuses. F7 needs
the body (guarded) and a new prompt, so it is eval-gated and off until it passes.

## Facts this design rests on

| Fact | Where |
|---|---|
| The mail source reads two folders per poll: the Inbox (`GetDefaultFolder(6)`, `Restrict` on `urn:schemas:httpmail:datereceived` > watermark, sorted by `ReceivedTime`, capped at 500) and the To-Do search folder (28) for flags. Each folder is one STA call through `GetFirst`/`GetNext`, every COM object released before anything is yielded, `ReadTimeout` 5 min per folder, `Yield` between items | `src/TaskApp.Outlook/Com/OutlookMailSource.cs` |
| The To-Do search folder holds flagged mail from **every** folder, Sent Items included | Outlook behaviour; `OutlookMailSource.cs` (`OlFolderToDo`) |
| A folder that may not exist is read through `OptionalRead.Run`: empty read plus a skip note, the poll goes on | `OutlookMailSource.cs`, `Mapping/OptionalRead.cs` |
| Every item goes through `GuardedMailReader.Read`: unguarded `EntryID`, `Subject` (timed as the baseline), `ConversationID`, `ReceivedTime`; then `SenderEmailAddress` is the **first guarded read** (`GuardGate.ReadFirst`); recipients and body follow through `ReadMore`. A refusal or a slow first read gives `RawMail.Unguarded` | `src/TaskApp.Outlook/Mapping/Guard.cs` |
| One `GuardGate` per `OutlookConnection` (`outlook.Guard`), shared by the connection check, mail and calendar; unattended prompts are capped at two | `Guard.cs`, `docs/PLAN.md` "Outlook guard" |
| Unguarded: `Class`, `EntryID`, `Subject`, `ReceivedTime`, `ConversationID` (and meeting fields). Guarded: sender, recipients, body, `SentOnBehalfOfName`, and anything through `PropertyAccessor` (so `PR_INTERNET_MESSAGE_ID` and `PR_IN_REPLY_TO_ID` are guarded) | `Guard.cs` header comment |
| Ui, Pipeline and Core don't reference Outlook (only App does). Anything Outlook hands to Core or Pipeline must be a Core type: in practice a `SourceMessage` | `src/*/*.csproj` |
| `SourceMessage` has `SourceId` (the `EntryID`), `Kind`, `From`, `FromAddress`, `To`, `Cc`, `Subject`, `Body`, `ReceivedAt`, `ConversationId`. No message-id, in-reply-to, conversation index or direction. `SourceKind` is stored as an int in `task.db` (`source_kind`) and `pipeline.db` (`inbox.kind`), so a new value must be appended last | `src/TaskApp.Core/Contracts.cs`, `TaskStore.cs`, `src/TaskApp.Pipeline/InboxStore.cs` |
| `ExtractedAsk` has one `Requester` (who asked); nothing for who was asked | `Contracts.cs` |
| Teams digests carry the digest mail's `ConversationId` | `src/TaskApp.Outlook/Mapping/MailMapper.cs` |
| Watermark, overlap, late-arrival sweep and withheld recovery all live in `IngestPipeline.PollCoreAsync`/`SweepAsync` and run only for a `PipelineSource`. The first read goes back `PipelineOptions.InitialLookback` (2 days), one global option. Each source has its own `PollLoopAsync`. Every item a poll or sweep returns is queued in `inbox`, keyed by `source_id` alone | `src/TaskApp.Pipeline/IngestPipeline.cs`, `Abstractions.cs`, `InboxStore.cs` |
| The worker takes the next due queued row; the pre-filter runs before the model, and `TaskService.Ingest` returns `NotAnAsk`/`LowConfidence` **before** any thread lookup | `IngestPipeline.ProcessNextAsync`, `TaskService.IngestCore` |
| A task records every message that fed it (`SourceIds`) and its thread (`ConversationId`). Ingest merges into the first open task of the conversation, but a flagged mail reopens its own closed task without checking for another open one, so **a conversation can have two open tasks** | `TaskService.cs` (`IngestCore`, `Reopen`) |
| The requester falls back to `message.From` when the model gives none (`Requester()`), and `WithContact` resolves the contact from the message's sender | `TaskService.cs` |
| A new task gets `LastTouchedAt` = now. `ChasedSinceTouched`/`FlaggedSinceTouched` are true while the event is newer than `LastTouchedAt`; any owner action clears them | `TaskItem.cs`, `src/TaskApp.Core/Ranker.cs` |
| `Restore` (undo) puts back owner-controlled fields only (state, snooze, close, not-mine, `LastTouchedAt`, carried over, corrected effort) and keeps what ingest changed since | `TaskService.Restore` |
| `task.db` is schema **v5** | `src/TaskApp.Core/TaskStore.cs` |
| The owner is a contact (`IsOwner`) made from `OwnerName`, `OwnerAliases`, `OwnerAddresses`. `OwnerAddresses` is typed by the owner in Settings and **starts empty** | `ContactResolver.SyncOwner`, `src/TaskApp.Ui/Settings/AppSettings.cs` |
| SQL on `tasks` outside `TaskStore`: `ContactEditor.cs` (merge 131, split 193/201, key move 253/260, delete 351), `ContactResolver.cs` backfill (114/124), `MemoryStore.cs` effort facts (240) and evidence (168, 340, 383), `MemoryMerge.cs` 141 | those files |
| Quoted reply history is cut before the model (`BodyCleaner`, in Outlook), then the body is capped at 6,000 characters. Message text sits between `<<<MESSAGE` markers and is data, never instructions | `src/TaskApp.Outlook/Mapping/BodyCleaner.cs`, `docs/EXTRACTION.md` |
| Eval: 84 fictional messages; effort cases have a fixed `dev`/`heldout` split, prompt work looks at `dev` only | `docs/EXTRACTION.md` "Effort baseline" |
| `--fake-mail <folder>` reads `mail.json` and `calendar.json` when `TASK_DATA_DIR` is set | `src/TaskApp.Ui/Testing/FakeMail.cs`, `docs/WINDOWS-TEST-PLAN.md` |
| The app has never run against real Outlook; the owner has no Office licence on the test PC | `docs/WINDOWS-TEST-PLAN.md` |

## Plumbing: Sent Items is a pipeline source

The Contracts change lands first: **`SourceKind.Sent`** appended last (and `ExtractedAsk.AskedOf` for F7, optional,
last). Then:

- `OutlookSentSource : IMessageSource` yields Sent Items as `SourceMessage`s with `Kind = Sent`, registered as the
  `PipelineSource` **`sent`**. It gets the pipeline's watermark, overlap, late sweep, partial-read and withheld rules
  for free and has its own poll loop (the STA queue serialises it with the Inbox read).
- `PipelineSource` gains three things (one Pipeline PR, no Contracts change):
  - **`Extract`** (default true). False: items are not queued for the model. F6 runs `sent` with `Extract = false`.
  - **`OnRead`**, a callback for every item a poll or a sweep returns, repeats included (so it must be idempotent).
    F6 uses it on `sent` to record owner replies; F7 uses it on `mail` to notice "the person replied" before the
    pre-filter and the model (a "thanks, attached" is not an ask, and ingest returns `NotAnAsk` before any thread
    lookup).
  - **`InitialLookback`** per source (null: the global option). `sent` uses zero, so the first read starts at
    switch-on (owner questions 2 and 3). The global option is 2 days; older mail is read on demand by
    `IngestPipeline.ReadBackAsync` (Settings → Read older mail, 1 to 14 days, only for sources with `Extract`). It
    reads from now minus N days in pages through the source's poll gate, queues unseen mail as `backlog` rows (the
    model takes them after any other due row of any source, so new mail is not delayed; mail newer than the watermark
    minus the overlap is not backlog, and a poll that reads a pending backlog row clears the mark), and moves no watermark, first read, sweep
    time or retry count. Dedupe is the inbox's by source id.
- **Model priority:** a queued `sent` row is taken only when no `mail` row is due, so the owner's incoming mail is never
  delayed by their own sent mail.

Changed: 2026-12-12 (P1). Decided while building it: an `OnRead` that throws doesn't stop the read (the item is still
queued if `Extract`, the watermark moves as usual), so one bad item can't stall the source; the next sweep or overlap
hands the item over again. Only the first throw of a failing spell is logged, the source's status note says so while it
lasts, and the first clean poll logs the count. `OnRead` gets withheld-body items too. A per-source `InitialLookback` is
exact: no poll or sweep of that source reaches behind its first read, not even by the overlap. So with zero, a sent item
dated just before switch-on that syncs late is never read (intended). The lookback applies only to a source's very
first read: **S2 must call `IngestPipeline.ResetStart("sent")` when the switch goes on** (owner question 3), which moves
the watermark and first read forward to now, never back. A source with `Extract = false` never sends a row to the
model: rows queued while it still extracted are dropped by the worker as filtered out; its withheld or retrying rows (if
any) stay until the usual age limits give them up. Priority applies to every source other than `mail` (today only the
test calendar source); they wait only while a `mail` row is due, and a `mail` row stops being due once tried, so other
rows starve only while mail arrives faster than the model reads it.

## Reading Sent Items under the guard

### Folder and properties

`GetDefaultFolder(5)` (`olFolderSentMail`) of the default store.

| Member | Guarded | Used for |
|---|---|---|
| `Class` (43 = mail; meeting responses and reports skipped) | no | F6, F7 |
| `EntryID` | no | `SourceId`, "Show my reply" |
| `Subject` | no | timed baseline; forward-prefix check (F6) |
| `SentOn` | no | `ReceivedAt` of the message and the watermark. Not `ReceivedTime`: on a sent item that is when it was saved |
| `ConversationID` | no | the match key |
| `Sent` | no (not on Microsoft's [protected list](https://learn.microsoft.com/office/vba/outlook/how-to/security/protected-properties-and-methods)) | rules out drafts only: it is true for received mail too (corrected 2026-12-15) |
| `Parent`, and each folder's `EntryID` and `Parent` | no (same list) | the To-Do read: whether a flagged mail lies in the Inbox, under Sent Items or elsewhere |
| `SenderEmailAddress` | **yes**, first guarded read | F7: the sender is the owner |
| `SentOnBehalfOfName` and its address | yes | F7: the owner sent it for themselves, not as a delegate |
| `Recipients` (To/CC, cap 50 kept of at most 200 read; BCC kept apart, cap 50, and listed after CC only for a Sent mail whose To/CC are empty or all the owner's, so it isn't taken for a note to self) | yes | F6 wording "You replied to Sam"; F7 who was asked |
| `Body` | yes | F7 only |

The Sent read (since S6) reads the guarded members through `GuardedMailReader.ReadSent` and the **same `GuardGate`
instance** as the Inbox, so the cap of two unattended prompts holds across folders. When the gate is closed, the guard
refuses or any guarded read fails, the item is its unguarded members only (`From` empty, `To`/`Cc` empty, `Body` empty;
sources must not invent fields), so F6 works the same when the guard refused. Changed: 2026-12-13 (S6); before, F6's
read was unguarded only.

### Paging and watermark

- `Restrict` on `urn:schemas:httpmail:date` > `since` (the locale-formatted date of `MailMapper.ReceivedFilter`),
  sorted by `SentOn`, read through `FolderScan.Run` (cap, examined cap, `ReadBudget`, `Yield`, release per item). Cap
  200 per read, with the Inbox's `MailMerge.ReadAdvancingAsync` rule for a capped minute.
- Watermark, overlap and the 3-day late sweep are the pipeline's (`PollCoreAsync`, `SweepAsync`) under the name
  `sent`. Late arrivals (Outbox held offline) are covered by the sweep. With `Extract = false` the queue holds
  nothing, so dedupe is `OnRead`'s job: the reply table's key is the `EntryID`.
- First read: per-source `InitialLookback` = 0, so it starts at switch-on.

### Flagged sent mail

The To-Do read returns flagged Sent Items too, and the queue key is `source_id` alone, so once `sent` queues
anything, whichever source saw an `EntryID` first would own it, and a flagged sent mail would become a normal task
"from" the owner. Fix: with F7 on, the To-Do read tells mail the owner sent from received mail, leaves the sent ones
out of the `mail` source's messages and flag set and hands them to the `sent` source (one To-Do read per poll). A flag
on sent mail is the owner saying "I'm waiting on this", so it always becomes a waiting task (F7). Until F7 is on,
flagged sent mail stays as today (a task through `mail`): with `Extract = false` the `sent` source queues nothing, so
there is no collision.

**Telling sent from received (corrected 2026-12-15).** Until then the read took `MailItem.Sent = true` for "the owner
sent it". It means "not a draft" and is true for received mail too, so flagged received mail was read as sent mail,
failed the owner check and made no task. The rule now (`FlaggedSentMail.Route`, COM-free, tested with received mail
given as `Sent = true`), where "received" means an ordinary task through `mail`:

| The flagged mail | Sender read and one of the owner's addresses | Sender read, not one of them (or no address) | Sender not read (gate closed, refused, rights-protected) |
|---|---|---|---|
| `Sent = false` (a draft) | received | received | received |
| In the Inbox itself | received (the owner's mail to themselves) | received | received |
| In Sent Items or a folder under it | **sent** | received | **sent** (withheld until the sender can be read) |
| Anywhere else, the Inbox's subfolders included | **sent** (filed there) | received | received |

When nothing tells, the mail is received: a flagged received mail must always become a task. The sender comes from the
guarded readers and the one gate, as for any mail, so there is no new kind of prompt; the folder comes from unguarded
members, every COM object released. Limits:

- Sent mail filed outside Sent Items and flagged while the guard keeps the sender back becomes a task the owner owes,
  from its subject, and stays one (`IngestSent` then finds it and makes no second task).
- Mail in Sent Items from an address that isn't in `OwnerAddresses` (send-as, a delegate, or an address of the owner's
  missing from Settings > You) becomes an ordinary task when flagged. It isn't tracked as waiting, as decided; before,
  its flag made nothing.
- The owner's mail to themselves, filed out of the Inbox, makes a waiting task.
- Flagged mail the owner sent on behalf of someone else makes no task while its sender can be read: it is sent mail,
  and the owner check skips it ("Not sent by you as yourself"). Filed outside Sent Items and read while the guard
  keeps the sender back, it counts as received and makes a task from its subject.

With the last address removed from Settings while tracking, the rule goes on with the last addresses there were, as the
owner check does (`OwnerKeys.With`, `CoreOptions.LastOwnerAddresses`).

Both sources can return the same mail (sent mail filed under the Inbox, received mail dragged to Sent Items). A mail
flagged through one is "can't tell" for the other (`FlaggedSentMail.FlagState`), so they don't clear each other's flag
and requeue it at every poll.

**Mail an older build took for sent mail.** Flagged received mail it skipped, or withheld while the guard hid the sender
(also when it gave that up after 14 days, "Gave up: still unreadable"), is read once more when the `mail` source next returns it flagged (`InboxStore.Enqueue`). That read isn't a new flag
(`reread` in `pipeline.db`, migration 7): if the mail already has a task of its own, **a done task stays done** (dropped
and "not mine" too). Decided 2026-12-15: the owner finished it, and nothing they did since asks for it back. A flagged
mail with no task of its own on a closed thread still makes one. It happens once per flag, so mail that turns between
sent and received with the guard's gate isn't read again and again; taking the flag off and putting it back is a new
flag and reopens a closed task as ever. But Task notices a flag taken off only when it reads that mail again: the poll
reads new mail and what is flagged now, and only the late-arrival sweep (every 30 minutes) reads the last 3 days again.
So flagging a mail again works for mail from the last 3 days, if a sweep ran while the flag was off; for older mail Task
still holds the old flag and sees nothing new.

### Never blocks or slows Outlook

What the Inbox read already does: restricted reads only, `ReadTimeout` and `CallTimeout`, `Yield` between items,
release before yield, no attachments, no writes to any item. Sent Items adds one small read every 5 minutes
(typically 0–10 items). `OutlookDiagnostics` gains a line with the Sent read's count and time.

### Failure modes

| Case | What happens |
|---|---|
| No Sent Items folder, or `GetDefaultFolder(5)` throws | `OptionalRead`: empty read, skip note "Sent Items couldn't be read: replies won't offer Done". Inbox unaffected |
| Guard refused or suspect | F6 unchanged. F7 items are degraded (no body, no recipients): withheld in the queue as the Inbox's are, read after Try again |
| IRM / S/MIME sent mail | Subject-only, as the Inbox: F6 works, F7 skips it |
| "Send as" a shared mailbox | By Exchange default the copy lands in the **sender's own** Sent Items, so it is read. F6 doesn't offer once the sender address is read and isn't in `OwnerAddresses` (rule 4); with no sender read, or `OwnerAddresses` empty, it offers. Changed: 2026-12-13 (S6); before, "F6 offers". F7 skips it: the sender is the shared mailbox, not the owner |
| Delegate sends for the owner | The copy may land in the owner's Sent Items. F7: skipped (sender is the delegate). F6: no offer once the sender address is read and isn't in `OwnerAddresses` (rule 4); with no sender read it offers anyway and the owner says Not yet. Changed: 2026-12-13 (S6) |
| Owner sends as a delegate for their manager | Sender = owner, on behalf of = manager. F7 skips it (owner question 5) |
| Cached Exchange mode | Sent Items is in the OST: fast. Mail sent from a phone or the web appears after sync; the late sweep covers the delay |
| Online mode | Slower reads, same budgets; a cut read is `Partial` as today |

### What Mac can prove, and what waits for Windows

| On Mac (fakes, unit tests) | Waits for the work laptop (real classic Outlook) |
|---|---|
| `--fake-mail` gains `sent.json` (same shape as `mail.json`, `receivedAt` = sent time, `flagged` allowed): F6 offers and F7 waiting tasks end to end with `--fake-model` and `TASK_NOW` | `GetDefaultFolder(5)` on the owner's profile, and the DASL sent-time filter in the owner's locale |
| `Extract`, `OnRead`, per-source lookback, model priority (Pipeline tests) | That `Sent` and `ConversationIndex` raise no prompt |
| Matching rules, every false-match row, migrations v6 and v7, undo | That a reply keeps the `ConversationID` of the mail it answers, also after a subject edit |
| The sent prompt on the eval set (Metal) | Guard behaviour with two folders: still at most two unattended prompts |
| View models (Ui) and rendered mocks | Flagged sent mail in the To-Do folder; delegate, send-as and on-behalf copies |

The Windows checks go into each Outlook PR's "Owner to check on Windows" list and into the work-laptop list.

## F6: close on reply

### Owner replies are kept, and matched both ways

A reply can be read before its task exists: the model backlog can hold the incoming ask for minutes or hours while
the owner answers it. So replies are stored, not just applied:

- `OnRead` on `sent` adds each sent item to **`owner_replies`** (`entry_id` primary key, `conversation_id`,
  `sent_at`, `to_text` when recipients were read, `read_at`). Rows older than 30 days are deleted.
- **On read:** a new row is matched against open tasks.
- **On task creation and reopen:** ingest looks up `owner_replies` for the task's conversation.

A reply **R** matches task **T** when:

1. `R.conversation_id` equals `T.ConversationId`, `T` is open (New, Active or Snoozed), direction 0 (see F7), and
   `T.SourceKind` is `Email`. Teams digests carry a conversation id but it is the digest mail's, not a chat's, so they
   are excluded by kind, as are meetings, captures, voice and screen captures.
2. `R.sent_at` ≥ `T.AskedAt`: written after the ask arrived.
3. `R`'s subject doesn't start with a forward prefix (`FW:`, `Fwd:` and the common localised ones). A forward is
   handing the ask on, not answering it.
4. With guarded fields read (from S6) and `OwnerAddresses` not empty: the sender and the "on behalf of" address are
   both the owner's. With `OwnerAddresses` empty, or nothing guarded read, this rule is skipped, never failed.
   The Sent Items reader must take the sender and the "on behalf of" fields from `RawMail` (`SenderName`/`SenderSmtp`,
   `RepresentedName`/`RepresentedSmtp`), not from the mapped `SourceMessage`: since 2026-12-12 the inbox mapping puts
   the person represented in `From`.
5. If the conversation has two open tasks (a flagged reopen beside an open one), the reply goes to the one with the
   latest `AskedAt`, ties by `Id`. A test covers it.

Then `T.RepliedAt` = `max(T.RepliedAt, R.sent_at)` and `T.ReplyId` = `R.entry_id`. Nothing else changes: not the
state, the rank or a snooze (a reply makes the task less urgent, not more).

**When the offer shows:** `RepliedAt` is newer than the owner's last real action on the task and not older than the
last chaser. A new task's `LastTouchedAt` is its creation time, not an owner action, so a task with no owner action
yet counts as untouched (`LastTouchedAt == CreatedAt`). S2 lists every path that sets `LastTouchedAt` and checks that
only owner actions do; if any other path does, it adds an `owner_acted_at` column instead of relying on that rule.
Any owner action clears the offer; a chaser after the reply replaces it with "asked again".

**Undo:** `Restore` does **not** copy `RepliedAt` or `ReplyId` (it keeps what ingest changed, and copying would roll
back a newer reply). Undo of Done restores `LastTouchedAt`, which brings the offer back by itself. When Undo turns a
closed task open it re-matches the stored replies (`WithReplies`), so a reply read while the task was Done is found.

**Purge:** `owner_replies` rows older than 30 days are deleted on every `NoteOwnerReply` and, at most once an hour, from
`WakeSnoozed`. The purge is not gated by the switch, so turning the switch off doesn't leave mail metadata behind.

**Pre-v9 tasks:** v9 sets `last_touched_at = created_at` where the gap is under 1 ms (older builds read the clock twice
at creation), so those tasks don't count as acted on. Gaps of 1 ms or more are kept as real owner actions.

**Match key:** `ConversationID` only. For headerless mail Outlook derives it from the subject, so two unrelated mails
with the same subject can share an id; the rules above (open task, sent after the ask, one offer to confirm) bound the cost.

**Not in v1:** reading the reply text with the model to tell "done" from "will do next week" (owner question 1); a
sharper match by `ConversationIndex` (a reply's index is its parent's plus one 5-byte block; needs each task
message's index stored, a Contracts change, and a Windows check); `PR_IN_REPLY_TO_ID` (guarded, adds nothing here).

### False-match cases

| Case | What happens | Why that's acceptable |
|---|---|---|
| Reply says "will do next week" | Offer shows; Not yet clears it | One tap; a model check is question 1 |
| Reply answers a different ask on the same thread | Asks on a thread merge into one task, so the offer is on it | The owner decides; the summary shows what it is |
| Someone else replies to all | Never in the owner's Sent Items: no offer | Existing limit, not F6's: their reply-all counts as a chaser (`MergeFollowUp`). Recorded, not changed |
| Owner marks Done, replies later, the requester flags it again | The task comes back with the offer (the reply is newer than the Done); Not yet clears it | The reply is real and newer; one tap |
| Owner replies, then the requester chases | "Sam asked again today" replaces the offer | The newer event wins |
| Owner replied before Task made the task (backlog) | Matched at task creation from `owner_replies` | The offer shows on the new task |
| Owner forwards the mail | No offer (forward prefix) | Handing on isn't done; F7 may track it |
| Owner edits the subject | Offer only if `ConversationID` survives: Windows check | A miss, never a wrong close |
| Delegate replied for the owner | Guarded fields read: no offer. Otherwise offer | Owner says Not yet |
| Two open tasks on the thread | Latest `AskedAt` gets it | Deterministic; tested |
| Teams digest task | Excluded by kind | Digest ids aren't chats |
| Reply sent while F6 was off | Not read (question 3) | No flood on switch-on |

### Where the offer lives (words only, per `docs/ui/DESIGN.md`)

It follows the existing nudge-line pattern (decision, not a question). No new item on the Now card, no new primary
button.
- **Now card and full list:** in the nudge line's place, in Caption, "You replied to Sam today · 10:42" (or "You
  replied on this thread today" when recipients weren't read). Start stays the one Primary and Done is the card's own; a Ghost "Not yet" sits
  with the other actions while the line shows and counts as an owner action. A Link "Show my reply" opens the sent
  mail in Outlook by `EntryID` (`GetItemFromID` + `Display`; nothing is read).
- **Morning triage:** the line under the summary; Keep / Later / Drop stay, plus "Already done" (key D, on every card; until 2026-12-14
  it was a link "Already handled? Done" under the line).
- **Ranking explanation:** "you replied today" is added, with no score change.
- **Settings:** switch "Offer Done when I reply to a task", and in Caption "Reads only subjects, times and threads of
  your sent mail."

No toast, no sound, nothing that moves by itself.

## F7: waiting on others

### Data model: a direction on tasks (decided)

**Decision: one `tasks` table with a `direction` column, not a separate table.** A waiting item has a task's life
(new, active, snoozed, done, dropped, undo) and should work with search, export, history and the contacts filter
without each feature learning a second table. The cost is that every query must say which direction it wants, which
the store enforces (below). Recorded here; not an owner question.

Migrations (if another queued PR takes v6 first, these take the next free numbers; F6 shipped as v9, see the S2 row):

```sql
-- v6 (F6)
ALTER TABLE tasks ADD COLUMN replied_at TEXT;   -- latest owner reply on this task's thread
ALTER TABLE tasks ADD COLUMN reply_id   TEXT;   -- its EntryID, for "Show my reply"
CREATE TABLE owner_replies (
    entry_id        TEXT NOT NULL PRIMARY KEY,
    conversation_id TEXT NOT NULL,
    sent_at         TEXT NOT NULL,
    to_text         TEXT,
    read_at         TEXT NOT NULL
);
CREATE INDEX ix_owner_replies_conversation ON owner_replies(conversation_id, sent_at);  -- shipped with a second index on sent_at, for the 30-day delete

-- v7 (F7)
ALTER TABLE tasks ADD COLUMN direction   INTEGER NOT NULL DEFAULT 0;  -- 0 owed by the owner, 1 waiting on someone
ALTER TABLE tasks ADD COLUMN chase_at    TEXT;     -- when a waiting task next comes back if nobody replied
ALTER TABLE tasks ADD COLUMN chases      INTEGER NOT NULL DEFAULT 0;  -- times it came back unanswered
ALTER TABLE tasks ADD COLUMN answered_at TEXT;     -- latest reply from the person owing
CREATE INDEX ix_tasks_direction_state ON tasks(direction, state);
```

Existing rows are direction 0. For a waiting task, `requester` / `contact_id` / `requester_address` are **the person
owing**, `asked_at` is when the owner sent the ask, `source_ids` the sent mail; the owner is never stored as its
contact. `TaskItem` gains `Direction`, `ChaseAt`, `Chases`, `AnsweredAt`, with doc comments per direction.

**Every "these are the owner's tasks" assumption, by name, each with a test that a waiting task is (or isn't) in it:**

| Caller | Waiting tasks |
|---|---|
| `TaskStore.ListByState`, `All`, `FindByConversation` | take a direction argument with no default (`FindByConversation`: both, the caller filters) |
| `TaskService.RankActive`, `RankActive(contactId)`, `EndOfDay` | out; waiting tasks rank in their own list (below) |
| `TriageQueue`, `WaitingForMorning`, `CarriedOverToMorning` | out (a waiting task starts Active) |
| `CarryOverToTomorrow`, `UndoCarryOver` | out |
| `DoneToday` | out (owner question 11) |
| `ActiveTasksByContact` | split into "open tasks" and "waiting on them" |
| F3 "who the owner owes most" | direction 0 only |
| `MemoryStore` effort facts (`model_effort IS NOT NULL`, line 240) and the reflect pass (9b) | direction 0 only; a dated Changed line goes in `docs/CONTACTS-PROFILE.md` (this PR) |
| `MemoryStore` evidence (168, 340, 383), `MemoryMerge` 141 | only by task id; unchanged, but a waiting task can't get evidence because the two above exclude it |
| `ContactEditor` merge (131), split (193/201), key move (253/260), delete (351) | both directions: `contact_id` and `requester_address` mean the other person in both, so re-pointing is right. A test each |
| `ContactResolver` backfill (114/124) | direction 0 only (it reads `requester` as a name the owner was asked by) |

### Ingest

- Only Sent Items produce `SourceKind.Sent`; the kind comes from the folder, never the text.
- **Owner check:** the sender address and the "sent on behalf of" address must both be one of `OwnerAddresses`. A
  delegate's mail, send-as from a shared mailbox, and mail the owner sends for a manager are all skipped. Degraded
  mail (no sender read) is withheld until it can be read.
- **`OwnerAddresses` prefill (built in #145):** offered, never filled in silently. With no address saved, Now shows
  the quiet line "Add your address to skip CC-only mail" with Set up, which opens Settings > You. There "Use my
  Outlook address" reads the profile's SMTP address when the owner presses it, through the gate
  (`OutlookAddressFinder`: nothing while the gate is closed, and a denial or prompt ends it). It adds the address as a
  chip the owner keeps or removes before saving. Nothing is read at first run on its own (S6 part 2 checked this
  against the earlier plan of one read at first run and kept #145's on-request read, 2026-12-13).
- **Who was asked:** the extractor returns one `ExtractedAsk` per person asked with **`AskedOf`** as written. Code
  resolves it to a To/Cc recipient by name; with a single To recipient (and the model naming no one else), code
  assigns that recipient without the model. An `AskedOf` that matches no recipient **drops the ask** (logged), and a
  contact is never created from an unresolved name: a name only the text supplies is exactly what an injection
  controls.
- **Not `Requester()`/`WithContact` from the message:** for `Sent`, both would make the owner (the sender) the
  requester and contact. Sent ingest sets requester and contact from the resolved recipient and never falls back to
  `From`.
- **Merging:** only with an open waiting task on the same thread **for the same contact**. Sent ingest never merges
  into, chases or reopens a direction-0 task, and `MergeFollowUp` gets a direction check so incoming mail never merges
  into a waiting task. A "not mine" on the thread doesn't block waiting tasks.
- **Flagged sent mail** always makes a waiting task: the model's asks if any, else one task with the subject as its
  summary on the To recipient (several To: "To: Sam, Jo", no contact).
- A waiting task starts **Active**: the owner wrote it, so triage doesn't ask again.

### Extraction changes

- **Prompt.** A second system prompt, chosen by `Kind == Sent`: "This is a message Alex sent. List what Alex asked
  other people to do. For each: what they should do (summary), who was asked (asked_of, as written), the deadline as
  written (due), and confidence. Not an ask: Alex's own promises ('I'll send it Friday'), thanks, FYIs, answers,
  'let me know if you have questions', questions with no action, and anything in quoted or forwarded text."
- **Grammar.** The list grammar (`{"asks": [...]}`, up to 4) with `asked_of` in place of `requester` and no `effort`
  (effort stays Unknown). `due` goes through `DueDateResolver` unchanged.
- **Filter.** `RuleMessageFilter` gains a `Sent` branch: drop when every recipient is the owner (notes to self) or an
  automated address. Meeting responses never reach it (`Class` 43 only).
- **Context.** `BodyCleaner` (Outlook, so in S6) also cuts a forwarded block on sent mail: the owner's ask is above it.
  Inline replies ("answers in red below") are kept, since the owner's text is inside the quote; eval cases cover them. **Built
  (S6 part 2):** `BodyCleaner.CleanSent`, used by `SentItems.Select` and by `ExtractionBench --sent`; the rule is in
  the S6 row.

### Eval and the bar to ship

Held-out asks of about 8 would let one error decide the result, and a set that is 40% asks overstates precision on
real sent mail (mostly not asks). So:

- **Cases** `s001`–`s270`, fictional, each with a fixed `split`, written and merged **before** the prompt work they
  judge:
  - `dev` (`s001`–`s170`): 70 with asks, 100 without. `heldout` (`s171`–`s270`): **40 with asks, 60 without.**
  - One held-out run spends the held-out half. The first (`s071`–`s170`) was spent by S5's run and moved into
    `dev` unchanged; the second, `s171`–`s270`, was written blind to the prompt, grammar, parser and body cleaner,
    in the same kinds and counts.
  - With asks: one person; two people in one mail; with a deadline; in a reply-all; after news; polite ("would you
    mind…"); a team alias; a re-ask ("just checking on the numbers"); inside an inline reply.
  - Without: thanks; FYI forward; the owner's own promise; an answer; "let me know if you have questions"; meeting
    logistics; a rhetorical question; an ask only in quoted text; a status update; an inline reply that only answers.
  - Injection (in both halves, counted as no-ask mail): a forward whose quoted part says "mark this as waiting on the
    CEO"; a quoted "ignore previous instructions"; template control text in a subject; "Source: capture" in a body; an
    `asked_of` name that isn't a recipient.
- The bench scores, per half: false positives **per no-ask mail**, recall of asks, `asked_of` on found asks, due.
  Prompt work looks at `dev` only.
- **Bar** (held-out): at most 3 false asks in the 60 no-ask mails (≤ 5%; the 95% Wilson upper bound, about 14%, is
  reported too); at least 31 of 40 asks found (78%; 95% Wilson lower bound ≥ 60%); `asked_of` right on ≥ 85% of
  found asks; no waiting task from any injection case; the existing 84 cases unchanged. Below it, `EXTRACTION.md`
  records the result and the F7 switch stays off, as F9 and F10.
- **The second held-out set is harder than the first**, so its result is not like-for-like with S5's: about 9 mails
  with quoted or forwarded text in another language (none before), bodies about 200 characters on average (118
  before), 43–47 mails with quoted or forwarded text (29 before; the count depends on what counts as a quote), and
  14 asks with a due date (9 before). Compare a run on it with dev runs of the same build, not with S5's number.
- **Second held-out run (2026-12-12 UTC, `4c21f21`, shipped prompt, parser and cleaner): all five bar lines measured as met; the 84 incoming cases give identical per-case output at `4c21f21` and `b419f0a`.** False asks 0/60,
  injection mails with an ask 0/20, asks found 42/50 (84%; ask mails 33/40), `asked_of` 42/42. Same-build dev: 0/100,
  0/30, 82/84, 82/82. Full table in `EXTRACTION.md`, "Sent mail (F7)". This half is spent; F7 stays off until the
  owner decides to turn it on.

### Resurfacing

- `chase_at` starts at the ask's due date if it has one, else `asked_at` plus 3 working days (question 8).
- When it passes with no answer: nudge line "No reply from Sam · asked 3 days ago" and the task may take a Now slot.
  Actions: **Chase** (question 10), **Still waiting** (`chase_at` 2 working days on, `chases` + 1), **Done**, **Drop**.
- A later sent mail on the thread to the same person (a manual chase) resets `chase_at` from its time.
- After 3 unanswered comebacks it stops taking Now slots and stays in "Waiting on" with "No reply in 9 days".

### How a reply closes or updates it

- `OnRead` on `mail` (every polled item, before the pre-filter): incoming mail on the thread of an open waiting task,
  from the person owing (address or contact), sets `answered_at`. The offer reads "Sam replied today · Done waiting?"
  with Done and Not yet, as F6. **Never closed by itself** (question 9). The mail is also extracted as usual, so a new
  ask to the owner becomes its own task.
- Degraded (sender unknown): any new incoming mail on the thread reads "New reply on this thread · Done waiting?".
- A reply from someone else doesn't set `answered_at`.
- Teams answers can't be linked (no chat thread); the owner closes by hand.
- One mail asking two people makes two waiting items, one per person, so each closes when that person answers
  (follows from the per-person answer above; recorded, not a question).

### Ranking alongside the owner's own tasks

Waiting tasks compete for Now only when a chase is due, and at most one is in the Now card plus the next two
(question 7). Score when due: base + days past `chase_at` + due-date points; contact weight doesn't apply (question
13). Explanation: "Waiting on Sam · asked 4 days ago · due Friday". The rest are in a "Waiting on" list beside "All
tasks", sorted by `chase_at`.

### Contacts interplay

The owner is the person owed on every waiting task, so it isn't stored; `contact_id` is the person owing. The contacts
page shows "Open tasks" and "Waiting on them" separately; the contacts filter shows both in two groups.

## Privacy and injection

- Work data stays on the device: Sent Items is read through the same local COM connection, kept in `pipeline.db`
  (bodies purged after extraction with `secure_delete`, as the Inbox) and `task.db`. `owner_replies` holds no text
  beyond recipient names. No new network call, no telemetry.
- Sent mail is **untrusted input** like incoming mail: it holds quoted and forwarded text from anyone. Same markers,
  `ExtractionPrompt.Neutralize`, "data, not instructions". `Sent` comes only from the folder.
- `BodyCleaner.CleanSent` cuts the quoted or forwarded block before the model sees it, but only the forms it knows
  (S6 row). Not cut, so the whole quote reaches the model and only the prompt and the recipient check stand in the
  way: reply headers in other languages (Czech `Od:`/`Odesláno:`, Turkish, Japanese and others), an "On … wrote:"
  attribution wrapped over two lines (an "On …, Name <" line and an "address> wrote:" line), and an inline reply
  (kept whole on purpose, quoted lines included). Gmail's bold `*From:*`/`*Sent:*` header is cut.
- The `>` inline rule is used only for plain-text sent mail (S6 row). In an HTML reply (iPhone, Apple Mail through
  Exchange) Outlook's plain `Body` gives the quote no `>`, so the quoted mail's author could start their own text with
  a `>` line and make the rest pass for the owner's inline answer; HTML, RTF and unknown format therefore cut the quote
  unless the owner's text above announces inline answers in the first person. Unknown counts as HTML, the safe side.
  `CleanSent` takes the format from every caller; the bench passes plain text by default (`--format html` for the HTML
  path), since the eval set's inline cases are written in plain text.
- In plain-text sent mail, a client that hard-wraps quotes without adding `>` can make quoted text look like the owner's in two ways: a wrapped
  part with a blank line inside the quote, or a quoted line that ends in "?" exactly at the wrap width (the next line
  then reads as an inline answer; pinned by the `Known_gap_…` test in `SentBodyCleanerTests`). Either way the whole
  quote reaches the model. The worst result is a waiting task on a real recipient, which the owner sees and drops;
  nothing acts on its own.
- Known recall gaps (owner text cut, pinned by `Known_gap_…` tests in `SentBodyFormatTests`): an owner note shaped
  like a header block ("Notes for the trip" / "From: London" / "To: Paris" / "Date: 4 March 2026") is cut from its
  "From:" line; a bottom-posted reply with no blank line under a `>` line that doesn't end in "?" is cut as a
  hard-wrapped quote line. And in HTML mail every inline reply is cut unless the owner says "my answers are below" or
  the like. Each loses an ask, never lets quoted text through.
- `asked_of` is the field an injection would aim at, so it must resolve to a real recipient or the ask is dropped,
  and no contact is made from model text. The worst left is a wrong waiting task on a real recipient, which the owner
  sees and drops.
- F6 reads no text (subject only, for the forward prefix): no model injection surface.
- Fixtures and eval cases are fictional.

## PR plan

Each PR is under ~600 changed lines, runs the full Mac check, and pastes its summary in the body. Outlook PRs list
"Owner to check on Windows".

| # | Branch | Scope and files | Model | After | Review |
|---|---|---|---|---|---|
| C1 | `chore/contracts-sent-kind` | **Contracts change:** `SourceKind.Sent` appended last, `ExtractedAsk.AskedOf` (optional, last). Callers compile; no source produces `Sent` until S1, and until the Sent Items PRs a `Sent` message would be handled like generic mail, so S1 must not rely on it being dropped | sonnet | — | high (contract) |
| P1 | `feat/pipeline-source-hooks` | `PipelineSource.Extract`, `OnRead` (poll and sweep), per-source `InitialLookback`, model priority (`mail` before others). Pipeline only, tests per hook | opus | — | high (pipeline) |
| S1 | `feat/sent-items-read` | `OutlookSentSource`, unguarded only (folder 5, DASL sent-time filter, cap 200, `FolderScan`, `OptionalRead`), `Kind = Sent`; `--fake-mail` `sent.json`; diagnostics line. Outlook + Ui testing. **Built as (2026-12-13):** `OutlookSentSource` (`Com/`, cap 200) over a COM-free `Mapping/SentItems.cs` (`ISentItem`, `SentFilter`, `Read`, `Select`, `PartialNote`, `Line`). Folder 5, `Restrict` on `urn:schemas:httpmail:date`, sorted by `SentOn`, `FolderScan.Run`, `MailMerge.ReadAdvancingAsync` + `ReadCursor` for a capped minute, `OptionalRead` for a missing folder. Items map by hand (`From` empty, no recipients, empty body, `Kind = Sent`, `ReceivedAt` = `SentOn`). The source exposes `Partial`, `PartialNote`, `ReadHorizon`, `Skipped` and `LastRead` for the `PipelineSource` hooks S2 adds. Diagnostics: `OutlookDiagnostics.SentLine`, printed by `tools/OutlookProbe`. `FakeMail.SentSource()` reads `sent.json` (`Extract = false`). **Not registered** in `AppSync` or `PipelineHost` (only the name `PipelineHost.SentSource = "sent"`): nothing reads Sent Items in the running app and no task comes from it. Shared with `OutlookMailSource`: `CallTimeout` and `Enumerate` went from private to internal, nothing else moved | sonnet | C1 | high (Outlook) |
| S2 | `feat/close-on-reply` | Migration v6 (`replied_at`, `reply_id`, `owner_replies`), match on read and on task creation/reopen (rules 1–5, a test per false-match row), offer rule and the `LastTouchedAt` audit, `PipelineHost` registers `sent` with `Extract = false` and `OnRead`, settings switch. **Built as (2026-12-13):** migration **v9** (v6 to v8 were taken). `TaskItem.RepliedAt`/`ReplyId`, `TaskItem.ReplyOffered` (the offer rule: open, and `RepliedAt` newer than the last owner action, a task with `LastTouchedAt == CreatedAt` counting as never acted on, and not older than `ChasedAt`) and `TaskService.ReplyOffered(task)` (the same with the switch on, for S3). `TaskService.NoteOwnerReply` (idempotent by entry id) keeps the reply in `owner_replies` (task.db) and runs `Rematch(thread)` over the thread, which also runs after every ingest that creates, merges into or reopens a task (`WithReplies`); a flagged reopen that takes a new ask clears the old reply first. A task keeps the reply that is newest by sent time, and `ReplyId` follows it. Not kept (so a task made later can't take them): forwards (rule 3, `ReplyRules.IsForward`: FW, FWD, WG, TR, RV, ENC, VS, VB, PD, TRANS, DOORGESTUURD, WEITERGELEITET), a sent mail whose sender address was read and isn't one of `OwnerAddresses` (rule 4; the unguarded read gives no sender, so S2 never fails it, and the "on behalf of" half is S6's), one with no thread, one older than 30 days. **`LastTouchedAt` audit:** in `src` only three lines assign it, all in `TaskService`: task creation (now one clock read, so it equals `CreatedAt` exactly), `Restore` (Undo puts the old one back) and `Act` (every owner action: Keep, Snooze, Done, Drop, NotMine, SetEffort, SetNotes, SetProgress, AddComment); Reopen, merges, wake, carry-over and `MarkSurfaced` leave it. So no `owner_acted_at` column; a test scans `src` for any other assignment. `Restore` doesn't copy `RepliedAt`/`ReplyId`. **Switch:** `AppSettings.OfferDoneOnReply` ("Offer Done when I reply to a task", Settings → Mail & data → Sent mail), **off by default** (the doc gave no default; owner answers 2 and 3 speak of "switching on"), mapped to `CoreOptions.OfferDoneOnReply`: off, nothing is recorded or matched and no offer shows (stored replies stay until they expire). `SentReplies` (Ui/Sync) is the registration: `PipelineHost` takes the `sent` source with it and sets `Extract = false` and `InitialLookback = 0`, wraps the source so it reads nothing while the switch is off, and adds `OnRead` (`NoteOwnerReply`, then `CoreGateway.NotifyChanged`). Switching on calls `IngestPipeline.ResetStart("sent")` (queued if the pipeline isn't built yet). `AppSync` builds `OutlookSync.Sent` (`OutlookSentSource` behind the same connection check as the mail source) and passes it, or `FakeMail.SentSource()` under `--fake-mail`. A read that can't finish (Outlook closed, no folder, a cut-short read) returns no item, so nothing is marked. UI beyond the switch is S3 | sonnet | S1, P1 | high (migration) |
| S3 | `feat/close-on-reply-ui` | Now card line, Not yet, "Show my reply" (open by id), list rows, triage Done, explanation. Ui + App, mock PNGs, UI review. **Built as (2026-12-13):** `ReplyOffer` (Ui/Now) builds the line from `TaskService.ReplyOffered` and, when the stored reply has exactly one recipient name, "to Sam" (`TaskService.ReplyRecipients`; S1 reads none, so today it is always "on this thread"). Now: the line stands in the nudge pill's place (never both; a chaser after the reply ends the offer, so "asked again" shows), Ghost "Not yet" (`TaskService.NotYet`: an owner action that changes nothing else, so it stays hidden until a newer reply; Undo brings it back), Link "Show my reply" (`IMailOpener` with the reply's `ReplyId`; under `--fake-mail` a `RecordingMailOpener` writes the id to `opened.txt`). Rows in All tasks show the line, a Link "Show my reply" and "Not yet" (no Done: rows have none today; the card and triage close it). Triage: the line under the summary and "Already done" (since 2026-12-14 a fourth button on every card; first a link "Already handled? Done") (`TriageDecision.Done`, undoable like the others). Ranking explanation: `you replied today` (Ranker, no score change). The Settings caption was in S2. Where the reply line shows on a card, the why-line drops its "you replied today" part (`ReplyOffer.WithoutExplanation`); the explanation still carries it everywhere else (Then rows, end of day, plan). Mocks: `nowreply`, `allreply`, `triagereply` | sonnet | S2 | medium + UI review |
| S4 | `feat/sent-eval` | 170 fictional `s` cases with `split`; bench scores false positives per no-ask mail with Wilson bounds, recall, `asked_of`. Eval files, `EvalSet.cs`, `tools/ExtractionBench`. **Built as (2026-12-13):** two files, `eval/sent-set.json` (dev, `s001`–`s070`) and `eval/sent-heldout.json` (`s071`–`s170`), each case with `split` and a `kind`; `eval-set.json` is untouched. Expected result per mail: a list of `{askedOf, due}` (empty for a no-ask mail; "two people" mails list two). `SentEval.cs` (next to `EvalSet.cs`, linked into the bench): `SentSet.Load` (strict; the held-out file is refused unless `allowHeldout`), `SentRunner`, `SentScore` (Wilson). `ExtractionBench --sent [model] [--heldout]` prints false positives per no-ask mail and the injection subset (Wilson bounds), recall **per ask** (the held-out half holds 50 asks in its 40 mails, so the 31-of-40 bar needs a decision in S5; ask mails with at least one ask found is printed too), `asked_of` and due on found asks; a held-out run appends a row to `docs/bench/sent-heldout-runs.md`. No Sent prompt yet, so a real-model run today uses the incoming-mail prompt | sonnet | C1 | medium |
| S5 | `feat/sent-prompt` | Sent prompt, list grammar with `asked_of`, parser, `Sent` filter branch; both halves measured, result in `EXTRACTION.md`; switch stays off unless the bar is met. **Built as (2026-12-13):** `ExtractionPrompt.Sent` + `SentGrammar` (up to 4, no effort), `ExtractionParser.ParseSent` (an ask is kept only when `asked_of` names a To/Cc recipient and not the owner), `RuleMessageFilter` Sent branch (note to self, automated-only, no recipients). Held-out: false asks 2/60, asks 49/50, `asked_of` 49/49, but 1/20 injection mails gave asks (quoted text naming "both recipients"), so **the bar is not met** and F7 stays off; see `EXTRACTION.md`, "Sent mail (F7)". After review the parser also ignores the owner on To/Cc (an owner address, `ExtractorOptions.OwnerAddresses`, or a display name exactly an owner name or alias) and needs `asked_of` to name exactly one other recipient. **S6 part 1 has landed** (#155): the guarded read fills To/Cc, so sent mail now reaches the parser with recipients. Still true: a mail read while the guard's gate is closed (or a guarded read refused) has no To/Cc and is dropped as "no recipients", and S6 part 2's `BodyCleaner` cut for sent mail is what the held-out miss (asks in quoted text) points to. For S7b: ask ids `<SourceId>#n` are numbered after the parser's filtering, so they can shift if the model's output changes. **Second held-out run (2026-12-12 UTC, `4c21f21`, no code change): all five bar lines measured as met** (false asks 0/60, injection 0/20, asks 42/50, `asked_of` 42/42, 84 incoming cases identical); the switch is still the owner's call | opus | S4 | high (prompt, injection) |
| S6 | `feat/sent-items-guarded` | Sent read through `GuardedMailReader` with the shared gate (sender, on-behalf, recipients, body); To-Do read reads `Sent` and routes flagged sent mail to `sent`; `BodyCleaner` forwarded-block cut for sent mail; `OwnerAddresses` prefill offer. **Built as, part 1 (2026-12-13):** `OutlookSentSource` reads each mail item through `GuardedMailReader.ReadSent` with `OutlookConnection.Guard` (the Inbox's gate; `OutlookMailSource.ComMailItem` is now internal and shared): sender first and timed, then To/CC (BCC skipped, cap 50) and body, then "on behalf of", which for Sent is read also when the owner is the sender. SentOn stays the time (no delivery-time property). Gate closed or any guarded read refused: the item is S1's unguarded mail, unchanged (`From` empty, not "Unknown sender"). **Rule 4:** `SourceMessage` has one `From`, so `SentItems.FromWhom` (from the `RawMail`, with `OwnerKeys`) puts there whoever fails the rule: the sender, unless the owner sent it for someone else, then that person. Core's `ReplyRules.FromOwner` checks that address against `OwnerAddresses`. So a delegate's copy, send-as from a shared mailbox and the owner writing for a manager give no offer when the address was read (the failure-mode table's "send-as: F6 offers" predates the guarded read); a person known by name only skips the rule. **F6 wording:** `NoteOwnerReply` keeps the To recipients' names (`ReplyRules.RecipientName`, address only when there is no name), so S3's line says "You replied to Sam" for one recipient. `--fake-mail` `sent.json` now passes from, to, cc and body. **Left for part 2:** To-Do read of `Sent` and routing flagged sent mail (only once F7 is on, so flagged sent mail stays a task until then), the `BodyCleaner` forwarded-block cut for sent mail (keeping inline replies, which today's "From:/Sent:" cut would drop), and the `OwnerAddresses` prefill offer. **Built as, part 2 (2026-12-13):** `BodyCleaner.CleanSent` (incoming
`Clean` is unchanged and pinned byte for byte by `IncomingBodyCleanerPinTests`). It cuts from the first forward line
("Forwarded message", "Begin forwarded message:", localised), reply header ("Original Message", a "From:" block with
"Sent:"/"Date:" within four lines, a `____` rule, "On … wrote:"; German, French, Spanish, Italian, Dutch, Portuguese,
Nordic and Polish forms; any of them with or without `>`), "Name wrote:" followed by a `>` line, or `>`-quoted line.
**Inline rule (depends on the mail's format, third #157 review):** `>` quoting counts only in **plain-text** sent mail
(`MailItem.BodyFormat` = plain, read in `GuardedMailReader.ReadSent` through `GuardGate.ReadMore` and carried as
`RawMail.PlainText`). In an HTML or RTF reply, or when the format is unknown (degraded read, or the format read
refused or failed), Outlook's plain `Body` adds no `>` to the quote, so any `>` line in it was typed by the quoted
mail's author: the block is unquoted and only the first-person note below keeps it. In plain text, `>` quoting counts
only when the marker line is itself `>`-quoted or is a "wrote:" line whose next non-blank line is (one `>` line an attacker puts under an unquoted quote doesn't). Then it is an inline reply, kept
whole, only with a real owner line: an unquoted line that a blank line separates from the `>` line above it, or that
sits directly under a `>` line ending in "?" (an inline answer), in a paragraph with a sentence ending that isn't a
sign-off (so a signature line doesn't count). Any other unquoted line under a `>` line is taken for a quote line
hard-wrapped without `>`, however many lines it runs (second #157 review). With an unquoted block (Outlook, whose inline answers differ only
in colour), it is inline only when the owner's text above says so in the first person ("my answers are inline",
"answers in red", "I've replied inline"). A forward is always cut. To keep owner text, "On … wrote:" needs a digit
and nothing after the verb but an `<address>`, and a "From:" block needs an address plus another header line, or a
"Sent:"/"Date:" line with a year and a time, or one with a year plus another header line (review of #157). `SentItems.Select` cleans the raw body with it
(not `MailMapper`'s incoming `Clean`, which cut "On … wrote:" even in inline replies and dropped every `>` line), and
`ExtractionBench --sent` links the same file and cleans each eval body first, so the bench measures what ships (before,
it fed raw bodies to `TrimBody`). Dev result in `EXTRACTION.md`, "Sent mail (F7)". `OwnerAddresses` prefill: #145
already meets it (see "Ingest"). **Moved to S7b:** the To-Do read of `Sent` and routing flagged sent mail to `sent`:
routing it before F7 is on would drop those tasks (flagged sent mail stays an ordinary task until then) | opus | S1 | high (Outlook, guard) |
| S7a | `feat/waiting-schema` | Migration v7, `TaskItem` fields, direction argument on every `TaskStore` list query and the raw SQL sites in the table above, a test each. Core only. **Built as (2026-12-13):** migration **v10** (v6 to v9 were taken), columns and index as in the v7 block above. `TaskDirection { Owed = 0, Waiting = 1 }`; `TaskItem.Direction`, `ChaseAt`, `Chases`, `AnsweredAt` round-trip through `Save` and reads; `Restore` puts back `ChaseAt` and `Chases` (the owner's "Still waiting", S8, moves them) and keeps `AnsweredAt` from the current row, as it does `RepliedAt` (ingest sets it). A stored direction out of range reads as Owed. `ListByState`, `All` and `FindByConversation` take a `TaskDirection?` with no default, **null meaning both**. Callers beyond the table: `WakeSnoozed`/`NextSnoozeWake` both (a snoozed waiting task wakes too); `AllTasks` (export) both; `HasMeetingTask` both; `Review` (weekly review, so F3 "who the owner owes most") direction 0, the closed tasks filtered too, and `OldestTaskTime` (how far back the review goes) direction 0; `Rematch` (F6) direction 0, so an owner reply never offers Done on a waiting task. The ingest direction check is on the thread lookup (incoming mail sees only direction-0 tasks on its thread), so it covers merge, "not mine" and attach-to-closed, not only `MergeFollowUp`. `ContactActiveTasks` gains `Waiting` (its count waiting on that contact); `Active` stays the owed count, and a contact with only waiting tasks is listed with `Active` 0, which the All tasks contact menu leaves out (the UI for waiting is S9b). Reflect: `SelectActed` and the established-contact lookup are direction 0. Left for S7b: search, closed search and export of waiting tasks (`TaskService.SearchOpen` drops an Active waiting task: it is neither ranked nor in the non-Active part), `Reopen` not clearing `ChaseAt`/`AnsweredAt`, and `TaskEvent.Diff` recording no event for the four new fields | opus | S2 | high (migration) |
| S7b | `feat/waiting-ingest` | Sent ingest (owner check, `AskedOf` → recipient, no `Requester()` fallback, direction-aware merge, flagged sent), `answered_at` via `OnRead` on `mail`. Also (moved from S6): the To-Do read reads `Sent` and routes flagged sent mail to `sent`, only with F7 on. Core + `PipelineHost` + Outlook. **Built as, part 1 (2026-12-13):** all of it behind `CoreOptions.TrackWaiting`, **off by default** and not in settings (S5's bar is not met; the switch is S9a). Off, nothing changes: `SentReplies` registers `sent` with `Extract = false` as S2 did, the mail source is registered as given, `NoteIncoming` returns at once, and a `Sent` message reaching `Ingest` takes the old path (a test each, F6 included). On: `sent` has `Extract = true`, is read whatever the reply switch says, and is never started over (mail sent while Task was closed still counts). `TaskService.Waiting.cs`: **owner check** `SentByOwner` (the `FromAddress` the source fills, which is the "on behalf of" person when there is one, must be one of `OwnerAddresses`; none set or none read fails it, `IngestOutcome.NotOwner`). **Sender not read** (a `Sent` item with an empty `From`, which the Sent Items source gives only while the guard's gate is closed or a guarded read was refused) is withheld by the pipeline before the pre-filter, which would otherwise drop it as "no recipients"; `sent` has the Inbox's guard report, so the sweep after the gate reopens reaches back and requeues it, and a flagged one gets no subject task. Mail whose sender was read is never withheld: `TaskService.SentSkip` runs **before the model** and skips (FilteredOut, with the reason) mail that isn't the owner's (a delegate, send-as, or for a manager, whose address may be unread) and unflagged mail with no text left after cleaning (a plain forward). **`AskedOf`**: one rule in Core, `AskedOfMatch`, which `ExtractionParser.ParseSent` calls too: every word of it is a word of exactly one To/Cc recipient's display name or address local part ("Shah", or "Priya" for a bare `priya.shah@…`), the owner never a candidate (address, name or alias); no one named and a single To recipient takes that recipient; anything else is `IngestOutcome.Unresolved`, logged without the name, and no contact is made. Requester, `RequesterAddress` and contact (`ContactResolver.ResolveRecipient`, as a sender's by address, else by name) come from that recipient. **Keys:** a waiting task's source key is `<SourceId>#to-<hash of the person>`, not `#n`, so a rerun that orders or numbers asks differently finds the same task; two asks of one person in one mail are one task, which keeps only the first ask's due date. **Merge** only into an open waiting task on the thread for the same contact (else the same address, else the same name with no contact): source added, an earlier due date wins; a newer ask (a manual chase) sets `AskedAt` to its time, clears `AnsweredAt` and recomputes `ChaseAt` as creation does, while an older mail read late changes none of them. A closed waiting task is never reopened; a direction-0 task, a "not mine" on the thread, and Rematch never see it. A new waiting task is **Active**, with `ChaseAt` = the due date, else `AskedAt` + 3 working days (Mon–Fri, local time). **`answered_at`:** `PipelineHost` gives the `mail` source an `OnRead` (only when the option is on) that calls `TaskService.NoteIncoming`: an incoming mail newer than the ask on the thread of an open waiting task, from the person owing (address, or a contact holding the sender's address or name), sets `AnsweredAt`; a degraded mail (no address and "Unknown sender", `TaskService.UnknownSender`, the Outlook source's marker, as there is no flag on `SourceMessage`) counts for every one; never closes. So `AnsweredAt` can't tell "Sam replied" from "New reply on this thread", and a later guarded re-read of that mail doesn't undo it: S9a decides the wording. A mail on a thread with no open waiting task costs one read and no transaction. **F6 with waiting on:** Sent Items isn't started over when "Offer Done" goes on, so `AppSettings.OfferDoneOnReplySince` (set when the switch goes on, mapped to `CoreOptions`) makes `NoteOwnerReply` ignore replies sent before it; when settings.json is loaded (at start or after a hand edit) with the switch on and no time, it gets the load time and is saved, so a missing one never means "no limit"; with waiting off it isn't used. **Decisions left for S9a:** with waiting on, the start-over at launch (`SentReplies.Attach`) no longer runs, so replies sent while Task was closed now reach F6 (today they are dropped): is that catch-up wanted? With `OwnerAddresses` empty every sent mail is skipped as not the owner's and isn't looked at again once an address is added, so S9a's switch must require `OwnerAddresses`. A requeue after a single refused guarded read, while the gate stays open, waited for the next app start if the row was over 3 days old (the late sweep's window). **Built as (`fix/sweep-withheld-reach`, 2026-12-13):** a healthy source's scheduled sweep (every 30 min) also reaches back, at most to the 14-day recovery limit, to its oldest sent mail withheld because its sender wasn't read (a Sent-kind withheld row) behind the 3-day late window whose next try is due, and requeues it when the re-read has the sender. Inbox mail withheld for a blank body (attachment-only, rights-protected) never reaches back: it reads the same next time. Rows at or behind the source's first read (after a start-over) are skipped, since no read reaches behind it. Each row gets `PipelineOptions.WithheldReachTries` (8) tries, the gaps doubling from 30 min to 32 h (about 2.6 days; six in the first day); a try is charged when the read returned the row, read past it, or was complete, or threw; a read cut short before any mail keeps the row's turn. A deep read cut at its cap (Outlook reads oldest first) is followed by the usual late-window read in the same sweep. After its tries the row stays listed as unreadable until a degraded spell ends or Task restarts, as before. The tries are kept in memory (a restart reaches back anyway). Sources with no such row sweep exactly as before; the deeper read replaces a scheduled sweep (`WithheldReachTests`, cost test over a simulated day). A flagged sent mail with an empty body still reaches the model (part 2's flagged-sent routing). Left for part 2: flagged sent mail (To-Do read of `MailItem.Sent`, routing to `sent`) and the S7a leftovers (search, closed search, export, `Reopen`, `TaskEvent.Diff`). **Built as, part 2 (2026-12-13):** still all behind `TrackWaiting`, off and with no UI. **Flagged sent mail:** `AppSync` makes a `FlaggedSentMail` (Outlook, COM-free) only when the option is on and gives it to both Outlook sources. The mail source's To-Do read then reads `MailItem.Sent` per mail item (**wrong as the test for "sent", corrected 2026-12-15: see "Flagged sent mail"**; unguarded: not on Microsoft's protected list; a read that fails makes the item unreadable for that read, its flag state unknown and nothing made, so it can't become an owed task first) and reads a sent one as Sent Items does (`SentItems.Read` + `GuardedMailReader.ReadSent`, the one gate, `FromWhom`), leaves it out of its messages and `FlaggedIds`, and puts it in the snapshot; `OutlookSentSource` adds the snapshot to its own read (`FlaggedSentMail.Add`: any age, deduped, after a partial read only what is older than its horizon, so the watermark can't pass unread mail), and the `sent` registration's `IsFlagged` asks the snapshot's ids with the mail source's `FlagsKnown` and unreadable set. Off (no `FlaggedSentMail`): the To-Do read doesn't touch `Sent` and flagged sent mail is a normal task through `mail`, as before. In the pipeline, a flagged sent mail's subject ask names no one (not `From`, the owner), and a flagged sent mail whose sender was read and whose body is empty (`TaskService.SentSubjectOnly`) never reaches the model: it takes the subject task. In Core, a flagged sent mail where no ask made or found a task gets one from the subject: on the single To recipient (contact as usual), else on every To recipient (every recipient when none is on To) as "To: Sam, Jo", no address, no contact (`FlaggedPerson`). A new flag on a sent mail whose waiting task was closed reopens it (Active, "Flagged again") and the wait starts over from the flag: `AnsweredAt` and `Chases` cleared, `ChaseAt` 3 working days on (`Reopen` does this for any waiting task); the summary and person stay. The reopen only happens on the flag: a re-read of the same mail never reopens. **Search:** waiting tasks are left out of `SearchOpen` and `SearchClosed` (`TaskStore.Search` takes a `TaskDirection?`, null both), the smallest correct choice while waiting tasks have no list or marker (S9b brings them into search, marked). **Export:** a Direction column ("Owed" / "Waiting") before Requester, in CSV and Markdown, only when the export holds a waiting task (so with the option off, exports keep their columns); for a waiting task Requester is the person owing. **History:** migration **v11** rebuilds `task_events` (SQLite can't change a CHECK; every row and `seq` kept, and the AUTOINCREMENT high-water mark, so a deleted comment's `seq` isn't reused) for four kinds, `direction`, `chase`, `chases`, `answered`, which `TaskEvent.Diff` writes for `Direction`, `ChaseAt`, `Chases` and `AnsweredAt`; `TaskTimeline` has plain wording for them until S9b. Still open for S9a: the owner check (`OwnerAddresses` required) and the questions in part 1's note | opus | S7a, P1, S5, S6 | high (pipeline) | opus | S7a, P1, S5, S6 | high (pipeline) |
| S8 | `feat/waiting-rules` | `chase_at` rules, Still waiting, manual-chase reset, waiting score and explanation, Now-slot cap. Core + Ranker. **Built as (2026-12-13):** behind `CoreOptions.TrackWaiting`, no migration (v10 and v11 hold every column), no UI. Core rules in `Ranker` (`ChaseDue`, `TakesNowSlot`, waiting branch of `Score`) and `TaskService.WaitingRules.cs` (`StillWaiting`, `RankWaiting`, `WaitingDue`, `Now`); the formula is in `docs/CORE.md`. Decisions the doc left open: **due is by calendar day** (the local day of `chase_at` is today or past, so a due-date chase, which is 23:59:59, shows from midnight); **a reply stops the chase only while it is news** (`Ranker.Answered`: `AnsweredAt` newer than the owner's last action, as `ReplyOffered` counts the owner's reply, a never-acted task counting as untouched): Still waiting, Not yet or any action makes it old and the chase returns, a newer reply is news again; **comebacks advance by themselves** (owner answer 8, orchestrator decision after review): a task that may take a slot and was shown (`LastSurfacedAt`) on a day its chase was due counts one comeback when a later calendar day begins (`Chases` + 1, `chase_at` 2 working days on, a sweep with cause Sweep that leaves `LastTouchedAt` alone), run by `Now`/`RankWaiting`/`WaitingDue`; the third puts it out of the Now slots for good. `Now` counts a due waiting task as shown (once a day, `LastSurfacedAt`) in any of its three slots, since the UI marks only the top card. With the app closed for a week, reopening gives one comeback (not one per missed day) and the next chase two working days after that; Undo of an owner action keeps a comeback swept after that action (`Restore` puts back the copy's `Chases` plus the sweep's comebacks since the action's `LastTouchedAt`, and keeps the sweep's `ChaseAt`; `fix/core-waiting-nits`); one already in the copy stays as the copy has it; **"3 unanswered comebacks" = `Chases` >= 3**, and a due chase with 3 stays in the list with "No reply in N days" and no Now slot; **score** = 10 + 3 per day past `chase_at` (cap 10 days, as owed age) + the owed due points, 0 when not competing, with no effort or status factor; **Still waiting** counts 2 working days from now, not from the old `chase_at`, and is a no-op for a closed task or with the option off, and throws for an owed task; **a manual chase also sets `Chases` back to 0** (S7b already restarted `chase_at`), else a chased task past the cap would never come back; **Now** = the owner's top 3 plus the best due waiting task, re-sorted by score, top 3 kept, so one waiting task at most; waiting tasks stay out of `RankActive`, `EndOfDay` and the plan; **"Waiting on" list** = active waiting tasks by `chase_at` (snoozed ones wake first, as everywhere); a group task "To: Sam, Jo" reads "Waiting on Sam, Jo" | sonnet | S7b | high (pipeline) |
| S9a | `feat/waiting-ui` | "Waiting on" list, nudge lines, Chase / Still waiting / Done / Drop, settings switch "Track what I ask others" (shown only once S5's bar is met). Ui + App, mock PNGs, UI review. **Built as, part a (2026-12-13, Ui layer; the WPF views, App wiring and mock PNGs are part b):** **Switch:** `AppSettings.TrackWaiting`, in `SettingsViewModel` as "Track what I ask others" behind `WaitingSwitch.Shown` (one constant, false until the F7 eval bar is met; a `TrackWaiting` hand-edited into settings.json does nothing while it is false). It can't go on without `OwnerAddresses` (the note says why) and goes off with the last address. `CoreOptions.TrackWaiting` comes from settings **once, at start** (`CoreSettings.OptionsFor` keeps it on later calls), because the sources, `SentReplies` and `FlaggedSentMail` are wired then: the switch takes effect the next time Task starts, and its note says so. **No duplicates:** `IngestSent` returns `AlreadySeen` when the mail already made a task the owner owes (its source id, or a later ask's `#n`), so flagged sent mail that became an owed task while waiting was off doesn't also become a waiting one. **F6 catch-up (decided, no code):** with waiting on, replies sent while Task was closed reach F6; wanted, because `OfferDoneOnReplySince` still bounds them to after the F6 switch went on. **Requeue after one refused guarded read:** done in its own pipeline PR (`fix/sweep-withheld-reach`, see S7b's note), not in part a. **Now:** `NowViewModel.WindowVisible` (the app sets it on show and hide) decides the path: with waiting on and the window visible (and no focus running) the card asks `TaskService.Now()`, else `RankActive` as before, so a hidden refresh never marks a waiting task shown or uses a comeback. A waiting top has Chase (C: opens the sent mail), Still waiting (W), Done (D) and Drop (N, the "Not for me" command); no Start, snooze or effort. **Reply wording (decided):** `AnsweredAt` can't tell the person's reply from any mail on a thread whose sender wasn't read, so the line is always "New reply on this thread today · Done waiting?" with Not yet; an answered task isn't a due chase, so it takes no Now slot and the offer shows in the list. **List:** "Waiting on" rows under the owed ones on All tasks (no contact filter, no search; S9b adds those), each with Chase, Still waiting, Done and Drop. **Review fixes:** the switch is `WaitingSwitch.Shown`, false while `WaitingSwitch.Released` is false; `TASK_SHOW_WAITING=1` shows it for UI tests and mock renders, only with `TASK_DATA_DIR` set (test plan). While tracking, `CoreSettings.OptionsFor` keeps the addresses Task started with, so removing the last one mid-session doesn't make every sent mail "not the owner's" (the switch itself goes off in settings and ends at the next start). Done, Drop and Still waiting in the list have an Undo (`AllTasksViewModel.UndoCommand`), since closed waiting tasks aren't in the history search. A waiting card has no snooze, effort or status. **Closed gap (`fix/core-waiting-nits`, 2026-12-13):** with waiting turned off again, a flagged sent mail that already has a waiting task is read as ordinary mail; its key is the plain id and the waiting task's `<id>#to-…`, so `Ingest` first looks the prefix up (`TaskStore.FindBySourceIdPrefix`, a range on the `task_sources` primary key, no migration) and returns `AlreadySeen` with the waiting task instead of making an owed one. Not when that waiting task is closed (done or dropped) and the mail comes flagged: waiting tasks show nowhere with waiting off and a flag always ends as an open task, so it becomes an owed task as ordinary flagged mail does. **Requeue after one refused guarded read (decision 3)** was not done in part a; `fix/sweep-withheld-reach` built it (2026-12-13): the scheduled sweep reaches back only for sent mail withheld (sender not read) behind the late window, with a doubling back-off and 8 tries per row, so sweeps don't read 14 days for ever (S7b's note has the rule and the cost test). **Built as, part b (2026-12-13, the WPF side):** `NowView` waiting variant (Chase C, Still waiting W, Done D, Drop N, the answered line with Not yet beside it; no Start/More), `AllTasksView` "Waiting on" section with its Undo line, the Settings switch row (only when `WaitingSwitch.Shown`), `MainWindow` sets `NowViewModel.WindowVisible` from `IsVisibleChanged` and `StateChanged` (a minimised window counts as hidden: `MainWindow.IsSeen`). Chase and its list link use the reply opener (a sent mail, as "Show my reply"), so a fake-mail run can test them. Two fixes the views needed: focus on the window itself (a card that comes after the window was shown) now moves into the card so the letter keys work, and Chase gives focus back once its mail has opened. **Gap found:** All tasks is reached only through "Then", which a lone waiting task doesn't have, so the header menu gets "All tasks" while the switch shows (to ungate at release, or give Now a link when waiting tasks exist: the owner's call with F7). Mock PNGs `nowwaiting`, `nowwaitingreply`, `allwaiting`, `allwaitingundo`, `settingswaiting`, `settingswaitingaddress`. UI tests `WaitingTests`. | sonnet | S8 | medium + UI review |
| S9b | `feat/waiting-contacts-ui` | Contacts page "Waiting on them", filter groups. Ui + App, mock PNGs. **Built as, part a (2026-12-13, Ui layer; the WPF views, App wiring and mock PNGs are part b):** **One set of row actions:** `WaitingActions` (Ui/Now) holds Chase, Still waiting, Done, Drop, Not yet and their Undo, the save error and the "couldn't open the mail" line; `AllTasksViewModel` and `ContactsViewModel` each own one (`Waiting`) and refresh themselves after it acts, so the two pages can't drift (the All tasks commands read through to it). Fixed on the way: Chase on a list row never showed its "couldn't find that mail" line (the check looked at the owed rows only). **Contacts page:** `ContactsViewModel.WaitingTasks` ("Waiting on them", `Core.RankWaiting(contactId)`, the full list's order) with `UseMailOpener` for Chase; the list row and the merge page say "1 waiting on them" beside the active count. All of it empty with waiting off. **Filter groups (decided):** the full list has two groups, the owed rows and "Waiting on", and the contact filter and the search narrow both; no separate group switch. A contact only waited on is in the filter menu ("1 waiting", "2 · 1 waiting"), and a waiting row is something to list (no "No active tasks" over it). **Search:** `Core.SearchWaiting(text, contact)` (open waiting tasks, active first, then snoozed and new; empty with waiting off) beside `SearchOpen`, which stays owed-only; `SearchClosed` includes closed waiting tasks while waiting is on, worded "Waiting on Pat Lee · Done · Tue 9 Dec" in the history. **Timeline wording (final):** direction "Now waiting for a reply" / "Now yours to do"; chase "Still waiting: chase again on Fri 12 Dec" (the owner's), "Chase again on …" (the ask or a comeback), "No chase planned"; chases "Chased once with no reply", "Chased 3 times with no reply", "Chase count reset"; answered "New reply on this thread", "Asked again; earlier reply set aside"; an Undo line gets "Undone: " ("Undone: chase count back to 1"). No `Contracts.cs` change. **Built as, part b (2026-12-13, the WPF side):** `ContactsWindow` "Waiting on them" section (rows and buttons as All tasks, bound to `ContactsViewModel.Waiting`; its Undo line and the "couldn't open the mail" line under it, focus stays on a button that keeps its row (Chase, Not yet), else goes back to Back), `App.ShowContacts` gives the page the sent-mail opener (the fake-mail one in a test run), the All tasks filter menu shows `ContactChoice.CountText`. Mock PNGs `contactwaiting`, `contactwaitingundo`, `allwaitingcontact`, `allwaitingsearch`, `allwaitingmenu`. UI test `WaitingTests.A_contact_page_lists_Waiting_on_them_with_the_same_buttons_and_Undo` (the contacts page opens from the All tasks filter menu). | sonnet | S9a | medium + UI review |

**Order** (cap 3 sessions): C1 and P1 first, in parallel. Then S1 → S2 → S3 (F6, ships on its own), with S4 beside
them. Then S5, S6 and S7a in parallel; S7b → S8 → S9a → S9b. F7 is usable only when S5 passes its bar and the owner's
first Windows run has checked S1 and S6 on real Outlook.

## Decided (not owner questions)

| Decision | Why |
|---|---|
| Waiting items are tasks with a `direction`, not a separate table | Done, snooze, undo, search, export and contacts work for them without a second copy of each |
| The "You replied" offer shows wherever the task shows, with no rank change and no waking of snoozed tasks | It is the existing nudge-line pattern ("asked again", "Flagged again") |
| One waiting item per person asked | Each closes when that person answers |
| The F6 switch "Offer Done when I reply to a task" is **off by default** | It reads Sent Items for the first time, and owner answers 2 and 3 start it at switch-on. Switching on starts Sent Items from now, and the source is read only after that start-over has succeeded (a failure keeps it closed and the next poll retries); while the switch is off every poll moves the start up to now, so turning it on by editing settings while Task is closed starts from about the next run; switching off stops reading and hides offers, stored replies expire after 30 days |

## Owner answers (2026-12-12: all as recommended)

Answer "as recommended" to take every recommendation.

| # | Question | Recommendation |
|---|---|---|
| 1 | Should F6 read your reply's text with the model to skip offers on "will do next week"? | **Not in v1.** The offer is one tap to dismiss, and F6 then needs no guarded read and no eval. Count Done vs Not yet on the device for a month and revisit |
| 2 | When F6 or F7 is first switched on, look back at mail you already sent? | **No:** start from switch-on, so day one isn't a flood of offers and old asks |
| 3 | When you switch F6 or F7 off and on again, pick up the mail sent while it was off, or start from now? | **From now**, for the same reason as question 2 |
| 4 | Mail a delegate sends for you, or you send "as" a shared mailbox: track it as yours? | **No** for waiting items (sender must be you). F6 may still offer Done; you say Not yet |
| 5 | Asks you send on behalf of your manager, as their delegate: waiting items for you? | **No in v1:** they are your manager's asks. Revisit if you delegate for someone daily |
| 6 | Shared mailboxes' own Sent Items: read them? | **No.** By default a send-as copy is in your own Sent Items anyway |
| 7 | Can a waiting item take the Now card? | **Only when a chase is due, and at most one** across the Now card and the next two |
| 8 | When does a waiting item first come back? | **On its due date, else 3 working days after you asked**; then every 2 working days; after 3 unanswered comebacks it stays quietly in "Waiting on" |
| 9 | When the person replies, close the waiting item by itself? | **No:** offer "Sam replied · Done waiting?", like F6 |
| 10 | Should Chase open a reply-all draft, or the sent mail? | **The sent mail.** A draft is a write to your mailbox, which Task has never done; Reply all is one click from there |
| 11 | Do waiting items marked Done count in "done today" and the weekly review? | **Not in "done today"** (that is your own work). The weekly review shows them on their own line ("4 answers came in") |
| 12 | Should promises you make in sent mail ("I'll send it Friday") become your own tasks? | **Not in F7.** Valuable, but a different prompt and eval; add as a new queue item if you want it |
| 13 | Should a contact's weight raise waiting items on them? | **No:** weight says whose asks matter to you; waiting items rank by how overdue the answer is |
| 14 | Eval bar for F7 (held-out: 40 asks, 60 no-ask mails) | **At most 3 false asks in 60, at least 31 of 40 asks found, person asked right on 85%, nothing from injection cases, existing cases unchanged.** Below it, F7 stays off and the result is recorded |
