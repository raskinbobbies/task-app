# Task: product plan

Task is a Windows app that collects work asks from Outlook, Teams (via Outlook), meetings and quick capture, and
tells the owner what to do next. It is built for an ADHD workstyle: too many items, things getting forgotten,
trouble starting. Everything runs on the device.

## Hard rules

- **Task itself sends no work data anywhere.** No cloud LLM, no telemetry, no crash upload, no Copilot, Graph or other
  Microsoft cloud API. The only network call Task makes is downloading the model file (from a fixed URL, with a SHA-256
  check) when the owner asks for it. When the optional Focus setting (`OpenFocusOnStart`, off by default) is turned on,
  pressing Start sends the task's ID, title, and email ID over a local current-user-only named pipe to Focus on the same
  PC; nothing leaves the PC.
- **Microsoft 365 Copilot is the owner's employer-approved assistant, outside Task; the clipboard, driven by the owner,
  is the only link** (changed 2026-12-14, `docs/COPILOT.md`). A prompt the owner copies out of Task carries task data
  (summaries, names, subjects, their note) into the employer's tenant: by the owner's action, into the assistant that
  already holds that mail and chat, never by Task. Task puts a prompt on the clipboard only when the owner presses a
  Copy button, after showing its text, and opts that copy out of clipboard history and cloud sync. It reads the
  clipboard only when the owner presses Paste. It never calls Copilot, runs an agent, plugin or connector, drives the
  Copilot UI, opens a Copilot link with a prefilled prompt (`?q=` or any link carrying text), or reads Copilot's or
  Microsoft 365's local files and caches. Pasted answers are untrusted like mail: parsed by code, proposed to the
  owner, never acted on by themselves. Only a link on a Microsoft 365 host (the owner's own SharePoint host once they
  confirm it) can be opened, in their browser, on their click; Task fetches nothing.
- **The model runs inside the app** (LLamaSharp / llama.cpp). No Ollama or other separate server.
- **Target machine:** a work laptop (Intel Core Ultra, Meteor Lake, Arc iGPU, 16–32 GB RAM), Windows 11,
  classic Outlook. Teams message previews are off, so Teams toasts carry no text.
- **No big lists in the main view.** One "Now" card and the next two. Everything else is behind a click.

## Sources

| Source | How | Notes |
|---|---|---|
| Outlook mail | Classic Outlook COM (late-bound, no admin consent) | Inbox, its subfolders + flagged items, since a watermark |
| Outlook calendar | Same COM connection | Drives the meeting-end prompt, and tells "plan my day" when the owner is busy |
| Teams | Teams "missed activity" digest emails arrive in Outlook | Parsed as `SourceKind.TeamsDigest` |
| Meetings | Prompt shortly after a calendar meeting ends: "Any actions from <subject>?" | Typed or spoken |
| People asking | Global quick-capture hotkey (from Drop), plus "capture clipboard" hotkey | |

- Changed: 2026-12-12. The calendar read now returns appointments with nobody invited (focus blocks, "Lunch") as busy
  time (`Meeting.Solo`, from the unguarded MeetingStatus). They never get the meeting-end prompt, and the guard's
  "organizer null, count 0" still means unknown, assume others. Solo items skip the guarded organizer/recipient reads.

**Outlook guard.** Outlook's Object Model Guard can prompt or refuse when another program reads senders, recipients
or message text. Decision: after a prompt or a refusal Task reads subjects and times only until the owner chooses Try
again, and never reopens on a timer (a timer would bring the prompt back). Detail in `src/TaskApp.Outlook/Mapping/Guard.cs`.
- Changed: 2026-12-10 (PR 34). One slow read is no longer final, because a few seconds of Outlook stalling looked
  like a prompt and degraded the whole session. It now stops guarded reads for that poll and allows ONE retry after
  15 minutes: fast means it was a stall (back to normal), slow again or any refusal is confirmed and stays until Try
  again. Unattended prompts are capped at two.
- Changed: 2026-12-10 (PR 34 follow-up). The suspicion from one slow read no longer expires after an hour. The expiry
  allowed a third unattended prompt when no guarded read happened for an hour (the laptop slept, Outlook was closed):
  the next slow read counted as a first one again. Now the first read after any gap is still the retry, so the cap
  of two holds. Cost: two stalls with no fast read between them, however far apart, are confirmed until Try again.
- Changed: 2026-12-12. Mail reads one more guarded member, `SentOnBehalfOfName` (and, when it differs from the
  sender's name, its SMTP address through `PropertyAccessor`; neither is read for the owner's own or no-reply mail), so the requester of "Jo on behalf of Sam" mail is Sam. Both go through
  `ReadMore` after the mail's full read: skipped when the gate is closed, never the read that decides about the guard,
  and a refusal or failure leaves the mail as before. The cap of two unattended prompts is unchanged.

**Known limit (Outlook mail).** A minute holding more than 5,000 mails is given up on: what was read is returned
and the rest of that minute is skipped. While that minute stays inside the late-arrival window, every sweep gives
up on it again and reports its read as partial. A mail being tried again then never counts a miss, so it stays
"trying" until `WithheldRecoveryLimit` instead of returning to skipped, and each such poll re-reads up to 12,500
items (the caps 500 to 5,000 in turn). Not fixed; recorded 2026-12-10 (PR 42).

**Inbox subfolders.** Mail rules file mail into folders under the Inbox, so the mail source reads every mail folder
under the Inbox (any depth, up to 200 folders) as well as the Inbox itself; on by default since 2026-12-12 (owner:
"I do need Task to read subfolders"). Folders outside the Inbox (other top-level folders, archives, other mailboxes)
are not read. Detail in `src/TaskApp.Outlook/Mapping/Subfolders.cs`. Settings > Mail & data has the switch
(`AppSettings.ReadSubfolders`, on when missing from an old settings.json) and the skip list (`SkippedFolders`: entry id
plus path, so the list shows with Outlook closed); `AppSync` hands both to the source on every settings change, and
the source's subfolder status note shows under the switch.
- One shared watermark, not one per folder: each folder is read from the same `since`, and in a poll a folder read cut
  short holds back newer mail from all folders (as a cut-short Inbox read does), so the watermark never passes mail a
  folder hasn't been read through. A folder Outlook fails to read (or a failed folder list with no earlier list to
  fall back on) holds the watermark at `since` for 3 polls in a row (sweeps and "Read older mail" don't count), then
  is named once in the status and let go; polls and sweeps stay partial, a "Read older mail" ends done and names it.
  Only "Outlook closed" or a guard refusal fails the whole read ("access denied" from a folder while the guard gate is
  open is that folder failing, not the guard); a timeout skips the folders left for that poll, and
  that folder (several take turns) is read last until it answers. A child folder Outlook can't list is named and held
  like a failed folder; the other folders are still listed. A late-arrival sweep (which never moves the watermark) is
  not held back. Each read reports a proof horizon (the time before which every folder was read without a gap), and
  the pipeline marks "Try again" mail gone only before it and before newer mail the read returned; with no subfolders
  that is the Inbox's cut point, as before. A sweep reads a folder cut at its cap on from where it got (up to 10 reads,
  1,000 mails), so a busy rule folder is read through in one sweep and doesn't block the proof. A sweep has one
  3-minute budget for all subfolders (it holds the source's read lock); folders it doesn't reach prove nothing and are
  read first by the next sweep. A failed or let-go
  folder or listing proves nothing (its mail is still in Outlook), so while one fails "Try again" rows wait for the
  14-day give-up. What Task never reads by design doesn't count: skipped folders, and a new folder's mail below its floor.
  Folders past the 200, deeper than 12 levels or past the first 1,000 listed (named in the status) do hold the
  proof back, as one may hold a "Try again" row (a read where any of them applies proves nothing). Mail a folder gets late (synced late, rule ran late, moved in) has an older received time and is found
  like late Inbox mail: by the 10-minute overlap or the 3-day late-arrival sweep, which reads every folder; a sweep cut
  at a folder's cap after its 10 reads resumes there at the next sweep (in memory), so even a very busy folder's late
  mail is found within a few sweeps. No per-folder watermarks for polls: they would add state without catching more.
- Cost: the folder tree is listed every 6th read (about 30 minutes), after a folder failed, or when the skip list
  changes; skipped subtrees aren't walked, and calendar work may run between folders. Then one Restrict on received
  time per folder per poll (the first 200 folders by path), each folder capped at 100 mails (raised while one minute
  holds more, as the Inbox's 500 is) with a one-minute read budget; the Inbox keeps its own cap and budget. A burst
  in one folder delays newer mail by a poll or two, never loses it; late mail behind a burst waits a few sweeps. Folder change hints (`PR_LOCAL_COMMIT_TIME_MAX`)
  are not used: skipping an unchanged folder would make a sweep that didn't return a mail look like "no longer in
  the Inbox".
- Folders are known by entry id (renames don't matter). A folder first seen after Task started (new, or taken off the
  skip list) is read no further back than `InitialLookback` (2 days) before it was seen; "Read older mail" has no such
  floor and covers subfolders. Only a folder Task hasn't read in this run gets a floor: one that drops out of a
  listing and comes back keeps its first-seen time, and once a listing has had a folder Outlook couldn't describe no
  folder gets a floor (one appearing may have been read before a restart). Otherwise a floor would hide a "Try again"
  row's mail and let the sweep mark it gone.
- The first 1,000 folders are listed, in Outlook's order (then the first 200 by path are read). Adding folders can
  push out one read before; while any folder is left out (cap, depth or listing cut), "Try again" rows wait for the
  14-day give-up rather than be marked gone.
- Moving a mail between the Inbox and a subfolder gives it a new entry id, so it is read again as a new message; the
  conversation merge keeps it on the same task (added as a source, no chaser; attached if the task is done). It costs
  one more model run. Known gap: a mail the model found several asks in, or one with no conversation id, gets
  second tasks when moved (the merge is only for single asks); a move-stable key (PR_SEARCH_KEY or the Internet
  message id) is the follow-up.
- The gone proof by id: a sweep can miss a mail moved between folders while it runs (into a folder already read, out
  of one not yet read), and a store that keeps the entry id on a move (PST may) would make a moved mail look gone. So
  before a sweep marks a "Try again" row gone (the horizon rule above still decides which rows are candidates), the
  mail source asks Outlook for it by id (`Namespace.GetItemFromID(entryId, inboxStoreId)`, the pipeline's
  `PipelineSource.ProveGone` hook, no `Contracts.cs` change). Only "not found" (MAPI_E_NOT_FOUND,
  MAPI_E_INVALID_ENTRYID, E_INVALIDARG) or found under Deleted Items (the owner deleted it) marks it gone. Found in
  any other folder of the store, it is not gone and keeps waiting (no miss counted) until a sweep returns it or the
  14-day give-up; that includes folders Task doesn't read (Archive, a skipped subfolder). On Exchange a move gives the
  mail a new entry id, so there the old id is "not found" and the row is gone as before (the moved mail is read again
  as new, see above); "found in another folder" mostly happens on PST and IMAP stores. A timeout (15 s per
  lookup), a guard refusal, Outlook closed or any other error proves nothing, so the row keeps waiting too. At most
  20 rows are asked per sweep (never-asked rows first, then those asked longest ago, so rows Outlook keeps finding
  take turns with the rest), each in its own short STA call (no guard prompt: `GetItemFromID`,
  `Parent` and `EntryID` are unguarded); after an answer that proves nothing the sweep asks no more, and the rest
  are asked at the next sweep. A read's reach uses the largest
  received time it returned (as on main), not the earliest delivery time.

## Pipeline

1. A source yields `SourceMessage`s (see `src/TaskApp.Core/Contracts.cs`).
2. A rule pre-filter drops obvious noise (newsletters, automated senders, CC-only, no-reply) before the model.
3. `IAskExtractor` turns a message into an `ExtractedAsk` (is it an ask, one-line summary, requester, due date,
   effort, confidence). Runs in the background, one message at a time, preferably when plugged in.
4. Core turns asks into `TaskItem`s, dedupes by conversation, and ranks them.

**Storage.** Everything is in one local folder, `%LOCALAPPDATA%\Task` (`TASK_DATA_DIR` overrides it, for tests):
`task.db`, the mail queue `pipeline.db`, settings, state, logs and models.
- Changed: 2026-12-10 (Windows tests T1). The mail queue moved from `%LOCALAPPDATA%\TaskApp` (a naming slip). Early
  builds' queue is moved once at start-up; if that fails it stays where it is and is used from there.

- Changed: 2026-12-11 (#49). A flagged mail whose body is withheld gets a task from its subject at once (before, none
  until the body was read). Queue migration 4 adds `inbox.subject_task`: set on such a row, it makes the body's later
  read update that task (never reopen it as a new flag); a new flag after an unflag clears it. Mail being tried again
  goes back to skipped only after its source has been unready for `RetryWait` in this run (before, the first unready
  poll at start-up sent every such row back). A failing `pipeline.db` reports the source state `QueueError` and is
  logged; it doesn't start that clock.
- Changed: 2026-12-11 (#49 follow-ups). Queue migration 5 sets `subject_task` on rows that only said so in their
  detail text. Unflagging a withheld mail is now recorded, so flagging it again is a new flag (it reopens a closed
  task); `subject_task` = 2 keeps the subject task marked for the body's read meanwhile.

## Ranking (deterministic, explainable)

Score from: due date proximity, requester weight (owner-set, e.g. manager ×2), age since asked (unanswered asks
climb), effort (quick wins surfaced when the owner says energy is low), snooze state. Every score must be
explainable in one line ("Due tomorrow · from Sarah (×2) · waiting 3 days").

## Rituals

- **Morning triage** (2 min): new items one at a time → Keep / Later (snooze) / Drop.
- **Now card**: one task, a "start 10 min" button, Done, Snooze, "not mine".
- **Resurfacing**: an unanswered ask comes back with "Sarah asked 3 days ago".
- **End of day**: what carries over; one tap to move it to tomorrow.
- **This week** (header menu, F3): the last seven days, one week back at a time: what got done, what slipped (due date
  passed, or snoozed 3+ times), and who the owner owes most (contacts with the most active tasks). Read only, no model.

## PR plan

| # | Branch | Scope | Depends on |
|---|---|---|---|
| 1 | `feat/app-shell` | WPF shell: tray icon, single instance, global hotkeys, quick capture window, settings file. Port from Drop | — |
| 2 | `feat/core` | Task model, SQLite store, ingest from `ExtractedAsk`, ranking + explanations, triage/snooze/done states, resurfacing | — |
| 3 | `feat/extraction` | Rule pre-filter, LLamaSharp extractor, prompt + JSON schema, eval set of fictional emails, benchmark tool, model download | — |
| 4 | `feat/outlook` | COM source for mail, flags, calendar; Teams digest parser | 2 |
| 5 | `feat/ui` | Now card + next 2, morning triage, end-of-day, ranking explanations | 1, 2 |
| 6 | `feat/meetings` | Meeting-end prompt, voice capture (port Drop's local speech) | 1, 4 |
| 7 | `feat/wiring` | Background pipeline: sources → filter → extractor → core, power/idle policy | 2, 3, 4 |

Next (approved 2026-12-11, before the remaining Windows test PRs): contacts and the work profile, PRs 1–10 in
`docs/CONTACTS-PROFILE.md`.

## Feature queue (approved 2026-12-11)

The owner asked for these after the contacts and memory PRs. Each row is one PR unless its note says otherwise.
Order: the small ones first (they fit beside the contacts UI PRs), then the Sent Items pair, then the model features.

| # | Branch | Scope | Model | Depends on |
|---|---|---|---|---|
| F1 | `feat/search` | Find any task, open or done, by text or contact. History view of done and dropped tasks | sonnet | contacts 6a |
| F2 | `feat/export` | Export tasks to CSV or Markdown, to a file the owner picks. On the device only | haiku | — |
| F3 | `feat/weekly-review` | What got done, what slipped, who the owner owes most | sonnet | contacts 3 |
| F4 | `feat/installer` | One setup file and an autostart entry that passes `--background`. Port from Drop | sonnet | first Windows run |
| F5 | `docs/sent-items-design` | Design note for F6 and F7: the Sent Items read under the Outlook guard, data model, how an owner ask differs from an incoming one. Opus second opinion before the split. Note: `docs/SENT-ITEMS.md` (PR plan C1, P1, S1–S9b) | opus | contacts 3 |
| F6 | `feat/close-on-reply` | When the owner replies on a task's thread, offer Done (never close without the owner) | sonnet | F5 |
| F7 | `feat/waiting-on-others` | Asks the owner made, read from Sent Items, resurfaced when nobody replies. Likely 2–3 PRs (source, extraction prompt and eval cases, UI) | opus | F5, F6 |
| F8 | `feat/plan-my-day` | Fit ranked tasks into free calendar gaps using the effort estimate. A suggestion; it writes nothing to the calendar | sonnet | contacts 8 |
| F9 | `feat/subtasks` | The model splits a Large ask into steps. Ships only if fictional eval cases pass a bar set in its design section | opus | memory 10b |
| F10 | `feat/draft-reply` | The local model drafts a short reply for the owner to edit. It never sends. Ships only if eval cases pass a bar. Note: `docs/DRAFT-REPLY.md` (PR plan D1a, D1b, D2, D3) | opus | F5 |
| F11 | `feat/copilot-import` | Import from M365 Copilot through the clipboard: Task copies a prompt, the owner runs it in Copilot and pastes the answer back; code parses it into proposals the owner keeps, merges or dismisses (never auto-added). 4 PRs: F11a **Contracts: add SourceKind.Copilot** (`contracts/source-kind-copilot`, sonnet), F11b the pure parser, link check and import prompt (`feat/copilot-parser`, opus), F11c proposals table, de-dup and Core API (`feat/copilot-import`, opus), F11d the From Copilot page (`feat/copilot-import-ui`, sonnet). Note: `docs/COPILOT.md` | opus | F11b waits for the owner's scrubbed Copilot sample (owner actions, 2026-12-14) |
| F12 | `feat/copilot-prompts` | Copy for Copilot prompts: draft reply (D4 stance and note; the summary is never quoted), task status (the pasted answer is proposed as an update the owner adds or discards; status offered, never applied), plan my day, meeting prep. Note: `docs/COPILOT.md` | sonnet | F11d, F10 panel |

Notes:
- F5–F7 read a second Outlook folder, so the guard rules in "Sources" apply, and the review level is high.
- F8–F12 have UI: rendered mock PNGs and a UI review before merge (F11a–F11c have none).
- F9 and F10 depend on what a 4B model can do. If the eval bar isn't met, the PR records the result and the feature stays off.
- The Windows test PRs T3b–T7 still wait for the owner's first Windows run.
