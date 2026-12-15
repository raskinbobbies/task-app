# Contacts and the work profile

Design note and PR plan, 2026-12-11. The owner approved both features on 2026-12-11; they come before the remaining
Windows test PRs. Docs only: nothing here is built yet. Hard rules from `docs/PLAN.md` apply throughout.

- **A. Contacts.** Today a task holds the requester as text (`TaskItem.Requester`) and `CoreOptions.RequesterWeights`
  is keyed by that text, so "Sam", "Sam Lee" and sam.lee@contoso.example count as three people. Wanted: a contacts
  table filled automatically, filter by contact, weights per contact, merge and split, the owner as a contact.
- **B. Work memory.** Short notes about the owner's job that the local model writes and keeps up to date from the
  tasks the owner acts on, shown in "What Task knows about your work" where the owner can edit them. v1 learns and
  shows your notes and effort facts; v2 adds notes the model learns; v3 feeds notes into the extraction prompt,
  kept only if the eval improves. Memory does **not** change
  ranking (out of scope). Changed: 2026-12-11, replaces the counted work profile (see "Work memory").

Changed: 2026-12-11: `RequesterWeights` (in A above and in the facts below) is deleted; ranking uses the contact's
`weight` (see "Weights and filter").

## Facts this design rests on

| Fact | Where |
|---|---|
| `RequesterWeights` is set only by tests (`RankerTests`, `TaskServiceTests`, `NowViewModelTests`); no settings or app code sets it | `src/TaskApp.Core/TaskItem.cs` |
| Requester = the model's `Requester`, else `SourceMessage.From`; the sender address is not stored on the task | `TaskService.Requester` |
| `From` = `MailItem.SenderName`, `FromAddress` = the SMTP address of `SenderEmailAddress` (Exchange X.500 resolved). Null under the Outlook guard, and for digests, captures and meetings. For "Jo on behalf of Sam" mail `From`/`FromAddress` are Sam's (from `SentOnBehalfOfName`; see "On behalf of"). | `MailMapper.cs`, `OutlookMailSource.cs`, `SmtpResolver.cs` |
| A digest chat's requester is the chat sender's display name; no address exists | `EXTRACTION.md` "Teams digests" |
| Owner name, aliases and addresses live in `AppSettings`; a requester the model gives as the owner becomes the sender | `AppSettings.cs`, `EXTRACTION.md` "Owner" |
| Undo of owner actions restores the task as it was (`TaskService.Restore(before)`) | `TaskService.cs` |
| Eval: 50 cases, 32 score effort; one effort case is ~3 pp | `tests/TaskApp.Extraction.Tests/eval/eval-set.json` |

Changed: 2026-12-11: the `RequesterWeights` row is how things were before PR 5.

**On behalf of.** In MAPI `SenderName`/`SenderEmailAddress` are who pressed Send (a delegate, or the shared mailbox
for "send as"); `SentOnBehalfOfName` is the person represented. So "Jo on behalf of Sam" is From = Jo today. This
design keeps that mapping; reading the represented sender is open question 7.

Changed: 2026-12-12 (owner decision on question 7, built as its own Outlook PR): the requester is now **Sam**.
`SentOnBehalfOfName` is read as one more guarded read per mail (`ReadMore`, after the mail was read in full, never the
read that decides about the guard). Its SMTP address is read whenever that name differs from the sender's (so also list
mail with a `Sender:` header), from `PR_SENT_REPRESENTING_SMTP_ADDRESS` (else `PR_SENT_REPRESENTING_EMAIL_ADDRESS` when
that is SMTP, else none, with no address-book lookup). `From` = Sam's name and `FromAddress` = Sam's address, or null
when only an Exchange DN is there (Jo's address never stays with Sam's name). Jo is dropped: `SourceMessage` has no
field for the sender and a "Sam (sent by Jo)" display would make a wrong contact name. A refused or failed read leaves
the mail as before (From = Jo). `From` stays the sender, with no on-behalf read at all, when: the sender is an
automated address (no-reply, notifications: the rule filter must still see it, `AutomatedSender` in Core); the
sender is the owner (the owner sending as a delegate, so their own words are not an ask from the person they write
for). `From` stays the sender after the read when: the name or address is the sender's ("send as"); the represented
person is the owner (so a delegate's mail for the owner is never "asked by the owner"). The owner is matched by name,
alias or `OwnerAddresses`, names compared as contact keys ("Rivera, Alex" = "Alex Rivera"); with none set in Settings
these cases can't be told apart.

## Data model

Everything goes in `task.db` (Core's `TaskStore`), schema **v4**, one migration in PR 1. `pipeline.db` is not touched:
it is a queue, and contacts and the profile are about tasks. One file means one transaction for ingest + contact,
and one thing to delete. The owner answered the open questions on 2026-12-11 (all as recommended, Q1 adds a column), so the schema is fixed.

| Table / column | Columns | Notes |
|---|---|---|
| `contacts` | `id` TEXT PK (Guid), `display_name` TEXT NOT NULL, `is_owner` 0/1, `shared` 0/1, `weight` REAL NULL, `confirmed` 0/1, `created_at`, `updated_at` | `weight` NULL = 1. `shared`: one address seen with two different names (below). `confirmed`: the owner edited, merged or weighted it. At most one `is_owner = 1` (partial unique index). |
| `contact_keys` | `kind` (`address` / `alias` / `name`), `norm`, `value`, `contact_id` FK → contacts ON DELETE CASCADE, `origin` (`auto` / `owner`), `added_at` | PK (`kind`, `norm`, `contact_id`). A unique index on (`kind`, `norm`) WHERE `kind IN ('address','alias')`: an address or alias belongs to one contact; a **name** may be held by several (two Sam Lees). |
| `contact_not_same` | `a`, `b` (ordered pair of contact ids), `decided_at` | The owner said "not the same person". Both FKs ON DELETE CASCADE. |
| `meta` | `key` TEXT PK, `value` TEXT | `contacts_backfilled_at`, so the backfill runs once. |
| `tasks.contact_id` | TEXT NULL, FK → contacts ON DELETE SET NULL, indexed | NULL = no requester, or its contact was deleted. |
| `tasks.requester_address` | TEXT NULL | The sender address when the requester is the sender. Evidence for split. |
| `tasks.owner_snoozes` | INTEGER NOT NULL DEFAULT 0 | Owner snoozes only (not carry-over). On `TaskItem`, so `Restore` puts it back. Kept for the deferred profile sections. |
| `tasks.model_effort` | INTEGER NULL | The model's effort when the owner changed it (Q1). NULL = not corrected. On `TaskItem`. |
| `profile_hidden` | `term` TEXT PK, `hidden_at` | Topics the owner hid. |
| `profile_state` | one row: `since`, `owner_note`, `summary`, `summary_built_at` | `since`: only tasks after it count (Reset sets it to now). `summary` is the exact text the model gets. |

Changed: 2026-12-11: `profile_hidden` and `profile_state` are not in v4; the profile tables moved to a later migration.

Changed: 2026-12-11: `model_effort` and `owner_snoozes` are now filled. `model_effort` goes back to NULL when the owner
picks the model's value again, and when a flag reopens the task with a new ask: a reopen drops the earlier correction,
because it was about the old ask and would otherwise count toward the new summary's words. An ask with no effort keeps
the task's current one as the best guess.

`tasks.requester` stays: it is what the message said, shown when there is no contact, and the evidence for split.

**Normalising keys.** Address: trim, lower-case. Name: trim, case-fold, collapse spaces, drop a trailing
"(Contoso)"-style suffix, turn "Lee, Sam" into "sam lee". Nothing fuzzier (no edit distance, initials or nicknames).

**Migrating.** The SQL migration only adds tables and columns (as v2 and v3; rollback is the same: an older build
refuses a v4 file). The backfill is in PR 3 with the name rules: once, in one `Atomic`, guarded by
`meta.contacts_backfilled_at`, it runs each distinct `tasks.requester` through rules 1, 3 and 4 and then writes the
meta row. It never runs again, so a deleted contact's tasks are not re-linked. Old tasks have no stored address; the
next mail from that person attaches one (rule 2) if they are the only contact with that full name. A sender whose
display name carries a suffix ("Lee, Sam (Sales)") never joins their backfilled contact: they get a second contact,
matched on the address only, until the owner merges the two (PR 4). `RequesterWeights` is deleted outright in PR 5 (nothing sets it); its tests
move to contact weights.

**Contracts.cs: no change.** `SourceMessage` (`From`, `FromAddress`, `Kind`) and `ExtractedAsk.Requester` are enough,
and the profile reaches the prompt through `ExtractorOptions`. Only Q4 (a model topic label) would change
`ExtractedAsk`, and that PR's title would say so.

## Identity resolution

Runs in Core at ingest, inside the ingest transaction, for every task that is created, reopened with a new ask, or
takes the body's ask (`FromBody`). Merges by conversation keep the task's contact. Inputs: the requester text, the
sender's name and address, the source kind, and the owner's name, aliases and addresses (added to `CoreOptions`).
**Wrong merges are worse than duplicates**: when in doubt, make a new contact and suggest it.

| # | Case | Rule | Automatic? |
|---|---|---|---|
| 1 | Owner | Address in owner addresses, or name/alias equals the owner's → the owner contact (made from settings at start-up; settings edits update its keys) | Yes |
| 2 | Requester is the sender, address known | Address key held → that contact, unless it is `shared` (then rule 3 on the name). Add the display name as a `name` key only while the contact has **no** name key. A second, different display name on the same address → mark it `shared`, add no more names, resolve this sender by name. No address key → rule 3 on the name; on a match, attach the address only if the matched contact has no address. | Yes |
| 3 | Name only, full name (2+ words) | An `alias` key matches → it. Else exactly one contact holds that `name` key → it. None or several → a new unconfirmed contact (several → also a duplicate suggestion). | Yes |
| 4 | Name only, one word ("Sam") | Only an `alias` key the owner added matches. Else a new unconfirmed contact "Sam"; a contact whose first name is Sam is suggested. | Alias only; else ask |
| 5 | Model names someone other than the sender ("Sam asked me to…" in Jo's mail) | Rules 3–4 on the requester text; Jo's address is **not** attached, `requester_address` stays NULL | As 3–4 |
| 6 | Teams digest chat sender | Rules 3–4 (no address exists) | As 3–4 |
| 7 | Capture, meeting, voice, screen capture | Rules 3–4 on the model's requester; "nobody" → no contact. Screen-capture `From` is OCR text: name rules only. | As 3–4 |
| 8 | Same name, different addresses (two Sam Lees, a personal address) | Never merged: the new address gets its own contact; the pair is suggested | Ask |

Shared mailboxes ("Team Inbox" sent as several people) and notification senders ("Sam Lee (Jira)" from one Jira
address) end up `shared` after the second name, so they don't gather everyone's tasks. The owner can clear `shared`.

Changed: 2026-12-11 (PR 3 review): rule 1 by name applies only when the requester has no address, and then only to the
owner's full name or an alias of two or more words. A sender with a known, non-owner address is never the owner by
name (a namesake), and a one-word alias alone ("Lex") is not enough.

Changed: 2026-12-11 (PR 3 review): rule 2 gives a new address to an existing contact only when that contact is the
one contact holding the full name (or the owner's alias for it) and has no address of its own. With several holders,
a mail from a new address gets a new contact (an address-less catch-all for the name never takes an address).

Changed: 2026-12-11 (PR 3 review): a sender's display name with a "(…)" suffix stripped ("Sam Lee (Jira)", "Lee, Sam
(Sales)") or one that is itself an address never joins an existing contact and never becomes a name key. Its contact
keeps that display name and matches on the address only, so it never collects name-only mentions of the person. On an
address-only contact, the first name seen becomes its display name (and a name key if undecorated). A second,
different name on the address marks it `shared`, compared with the keys and the display name. A decorated sender on a
shared address stays with that address's contact, since it has no name that is safe to resolve by. Trade-off: a
person whose mail always carries a suffix ("Lee, Sam (Sales)") stays a duplicate of their backfilled or digest
contact until the owner merges them (PR 4). A wrong merge is worse than a duplicate.

Changed: 2026-12-11 (PR 3 review): the owner and `shared` contacts never match by name (rules 2–4).

Changed: 2026-12-11 (PR 3 review): rules 3 and 4 no longer make a new contact per mention. A name-only mention goes
to an alias, else (full name) the one contact holding the name, else the one holding it with no address. If there is
none, one address-less contact is made and then reused. Rule 4 does the same for one-word names.

Changed: 2026-12-11 (PR 3 review): a task taking a new ask keeps its contact while that contact still holds the
requester's name (and the sender's address, if any). A merge that fills a task's missing requester resolves its
contact. The backfill groups requesters by normalised name, oldest spelling first, and runs off the UI thread.

**Suggestions** (PR 4), never a popup: pairs holding the same normalised full name, or a one-word contact whose word
is another contact's first name, minus `contact_not_same` pairs. Shown as "N possible duplicates" on the contacts page.

- **Merge** (keep A, fold in B): B's keys and tasks move to A, A becomes confirmed, B is deleted. **Undo** right after
  is in memory, like `Restore`: the view keeps B's row, keys and moved task ids until the next action or close.
  Nothing is kept for later undo, because tasks that arrive after a merge would be missed by a replay.
- **Split** (any time): pick keys to move out → a new contact gets them; every task of the contact is re-resolved from
  its own evidence (`requester_address`, then `requester`) against the two. The pair goes into `contact_not_same`.
- **Edit**: rename, add or remove an alias or address (an address or alias another contact holds is refused with
  "Already on <name>", offering Merge).
- **Delete**: removes the contact, its keys and its `contact_not_same` rows; its tasks keep their requester text.

Changed: 2026-12-11 (PR 4): how the operations treat special contacts and keys (`ContactEditor` in Core).
- Rule 1 by address also matches an address the owner contact holds (merged or added by the owner), so such an
  address goes to the owner and never marks it `shared`.
- The owner contact's `owner`-origin keys are its settings: Edit, Split and Remove refuse them, and rename and delete
  of the owner are refused (both go through settings). Addresses the owner adds to it, and keys a merge moves onto
  it, are stored as `auto`, which the start-up settings sync leaves alone. Names and aliases for the owner are refused
  here: rule 1 by name reads settings only, so they belong there. On other contacts the owner's edits are `owner`.
- Merge: the owner can only be the kept contact, and only with an explicit confirmation (the page asks a second time):
  the folded addresses become the owner's, so that person's asks would read as the owner's own. A `shared` contact
  can't be merged either way (it gathers several people); clear Shared first. A name both hold stays once on the kept
  contact. The kept contact takes the folded one's weight if it has none, and its "not the same" pairs. Merging a pair
  marked "not the same" is allowed (the owner's later word) and drops that pair. An address-less catch-all may be
  merged like any contact; the next name-only mention of a name several contacts hold still makes a new catch-all.
- Undo of a merge also returns tasks that reached the kept contact since from one of the folded addresses. The kept
  contact's name, weight and confirmed state go back only while they still hold what the merge set; later changes
  (a rename, `shared`) stay. It refuses (changing nothing) when a folded address or alias is now on another contact.
- Split: at least one key moves and one stays. A task moves when its `requester_address` is a moved address, or (no
  address match) its requester is a moved name the contact no longer holds. If the contact's display name was a moved
  key, it takes the first key it keeps; removing that key does the same. The new contact gets the contact's weight.
- Suggestions skip the owner (a namesake must never be one click from joining it) and `shared` contacts, and compare
  display names too, so a decorated "Lee, Sam (Sales)" is suggested with "Sam Lee".
- Undo restores the kept contact's `confirmed` state only if its row is unchanged since the merge, and skips a "not
  the same" pair whose other contact was deleted since. It never moves a task that was the kept contact's at the merge.

Changed: 2026-12-11 (contacts merge memory): what the operations do to work memory.
- Merge moves the folded contact's notes and tombstones to the kept contact before deleting it, re-keyed
  (`MemoryText.Rekey`). A moved note whose new key has a tombstone is dropped, not revived. A moved note whose key a
  kept note holds folds into it: the kept note keeps its text and origin, gains the evidence (no duplicate rows),
  stays pinned if either was, and takes the stronger strength. A moved tombstone whose key a live kept note holds is
  dropped. Undo puts back every memory row the merge changed (ids, keys, strength, pinned, times, evidence,
  tombstones); evidence for a task deleted since is left out.
- Split leaves every note with the original contact: a note isn't tied to a key, so nothing says which side it is
  about. The owner can move one by editing it.
- Delete removes the contact's notes and their evidence (cascade). Its tombstones stay; they name a contact that no
  longer exists, so they match nothing.

Changed: 2026-12-12 (contacts merge memory review): owner notes and undo.
- On a collision an owner note beats a model or code note, whichever contact it is on: the surviving row keeps the kept
  note's id, takes the owner note's text and origin, and gets the evidence of both. Two owner notes keep the kept
  contact's. Strength is compared as of now (decay applied to both), and the row is confirmed now.
- A moved owner note clears a tombstone on its new key (as an owner add does); undo restores the tombstone. A moved
  model or code note is still dropped by it.
- Once memory about either contact changes after a merge (a note or tombstone the merge wrote is edited, reinforced,
  deleted or written again, or a key undo would restore is taken), the merge can no longer be undone, and the page
  says so. Undo then changes nothing. Evidence lost because a task was deleted doesn't block it.

## Weights and filter

`Ranker` takes the weight from the task's contact (`weight` or 1); no contact weighs 1. The explanation uses the
contact's name: `from Sam Lee (×2)`. Ranking is otherwise unchanged. The filter is `RankActive(contactId)` plus open
task counts per contact for the picker.

Changed: 2026-12-11: the picker counts active tasks only, so each number equals what the filter shows. A shared
contact's tasks are explained with the requester's name, not the contact's.

Changed: 2026-12-11: the owner sets a weight only to 0.5, 1, 1.5, 2 or 3 (`TaskService.SetContactWeight` refuses
anything else, and 1 is stored as unset), so one chip always shows the current weight. The owner's own weight is kept
on their contact row like anyone's, not in owner settings: this is intended.

## Work memory

Changed: 2026-12-11. The owner asked for memory, not counts: "more like the model 'learns' as tasks come in and
eventually over time, like Claude, is able to have memory and know about my job". Counted topics, the topic Hide
list and `profile_state` are gone (PR #60 drops those tables from v4); the memory below replaces them, in its own
later migration. Owner decisions Q4 and Q5 no longer apply; Q1 (effort correction) is now a memory input.

**What to expect (for the owner).** A small notebook about your work that you can read and edit, not a chat. It holds
at most 60 short notes Task wrote plus up to 40 of your own, and learns at most once a day. It knows nothing about
mail you never acted on: it learns only from tasks you finished, dropped, marked "not mine" or whose effort you
changed. Expect the first learned notes after one to two weeks of normal use; until then it shows your own notes
and effort facts.

**What a local 4B model can do here.** Qwen3-4B (about 3 s a call, one inference at a time) can name what a few
short task lines have in common. It is poor at inferring roles or relationships it was never told, and it can't be
trusted to write free text that later goes into a prompt. So **the model fills fields and code writes the
sentence**; code also does every count, the effort, de-duplication, decay and caps. Roles and relationships come
only from the owner.

### Notes

| Kind | Written by | Fields | Sentence (code-made) | Evidence allowed |
|---|---|---|---|---|
| `role` | owner only | free text | as typed | — |
| `work` | model or owner | `topic` | "Pricing proposals: usually Large for you (4 of 5 corrections)." or "…: recurring work (6 done)." | Done, effort corrected |
| `person` | model or owner | `topic`; `contact_id` set by code from the evidence | "Lena Fischer often asks for pricing proposals." | Done, effort corrected, all from that contact |
| `not_mine` | model or owner | `topic` | "Holiday rota requests: you usually drop these (3 times)." | Dropped, not mine |
| `term` | model or owner | `name`, `gloss` | "Northgate Logistics: customer in pricing work." | Done, effort corrected |
| `effort_fact` | code only | a word from task summaries | "Tasks about \"access\": usually Quick for you (5 of 5 corrections)." | Effort corrected |

`topic` is 1–4 words, `name` 1–4 words, `gloss` 1–5 words; all model fields are noun phrases checked by code
(below). **Effort is never the model's:** it is the most common corrected value among the last 5 owner corrections
behind the note, shown only with 2+ corrections. `effort_fact` needs no model at all: a summary word that appears in
3+ corrected tasks, all corrected to the same value.

Each note row: `kind`, the fields, `key` = (kind, contact_id, normalised topic or name; normalised = lower-case,
stop words out, plural `s` stripped), `origin` (`owner`/`model`/`code`), `pinned`, `strength`, `created_at`,
`confirmed_at`. Evidence: `memory_evidence(memory_id, task_id, action, at)`, both FKs cascading. **Tombstones:**
`memory_tombstones(key, deleted_at)`; deleting a note writes one and any later add with that key is rejected, so a
delete sticks. Reset clears them. `memory_state` holds the watermark and `paused`. Owner and pinned notes outrank
model ones and never decay or change without the owner.

Changed: 2026-12-11: tombstones block model and code adds only. An owner add (or edit) with that key clears the
tombstone, so a note deleted by mistake can be typed again without Reset.

Changed: 2026-12-11: `memory_state` also holds `last_run_at`, `last_run_tasks` and `reset_at`. Effort facts count only
tasks with `last_touched_at` after `reset_at`; without it Reset would delete them and the next pass would bring them
straight back. Known limit: a task has no correction time, so a task corrected before Reset counts once more if it is
touched again after it.

Changed: 2026-12-11: effort facts are capped. A word still needs 3 corrected tasks, but everyday words (verbs such as
"send" and "update", "team", times, weekdays, months) make no fact, and at most 10 are kept: pinned ones first, then
those with the most tasks. Uncapped, six corrected tasks could give 14 facts.

Changed: 2026-12-13 (S7a): effort facts and the reflect pass read only tasks the owner owes (`tasks.direction = 0`).
Tasks waiting on someone else (docs/SENT-ITEMS.md, "F7: waiting on others") never feed memory: the reflect pass
neither picks them nor counts them as a contact's earlier history, and a corrected effort on one makes no fact.

### Learning: the reflect pass (v2)

Not per incoming mail. A background pass over tasks the owner **acted on**:
- **Selection by state and flags**, not `LastTouchedAt` alone (Keep and SetNotes also touch it): Done, Dropped,
  `NotMine`, `model_effort` set, or `owner_snoozes` ≥ 3, with `LastTouchedAt` above the watermark and no evidence row
  yet for that task and action. The watermark becomes the largest `LastTouchedAt` processed, never "now".
- **Undo first:** each pass starts by deleting evidence whose task no longer matches its recorded action (Done undone,
  effort reset); a model note left with no evidence is deleted.
- **When:** through `ConditionsRunPolicy` (plugged in or idle), at most once a day, or sooner after 10 new acted tasks,
  and only while the mail queue is empty, re-checked **before each batch**. The model gate is a plain
  `SemaphoreSlim`, not a priority queue, so mail that arrives mid-call **waits for one full reflect call**. PR 9a
  measures that call on the Mac (output capped at 200 tokens) and records the figure here. A cancellation token goes
  into generation and fires on pause, Reset and exit.
- **Input**, one call per batch of up to 8 acted tasks plus up to 20 existing notes with the same contact or a shared
  topic word, inside a `<<<TASKS` fence the system prompt calls data:
  `t3 | done | effort large (model said medium) | from Lena Fischer | Draft pricing proposal for Northgate Logistics`
  Summaries are the extractor's output (at most 12 words), neutralised again. No mail body is ever input.
- **Output**, forced by a GBNF grammar: `{"notes":[…]}`, at most 4, each `{kind, topic | name+gloss, tasks}`; `kind`
  is one of `work`, `person`, `not_mine`, `term`; text fields allow only letters, digits, spaces, `'` and `-`;
  `tasks` are batch ids. The model has no revise or retire: the only field that changes over time, effort, is
  recomputed by code from the latest corrections, so a new value needs most of the last 5 (at least 3 newer ones).
- **Code checks each note**, dropping failures with a counted reason (never the text):
  - evidence: 2+ tasks, all in the batch, of an allowed action for the kind (table above); `not_mine` and `work` need
    2+ contacts, `person` needs all evidence from one contact;
  - grounding: every evidence task's summary shares a content word with the topic or name;
  - wording: no deny-list word (ignore, disregard, always, never, must, should, mark, treat, instruction, prompt,
    system, rule, urgent, priority, override…), no negation (not, no, don't, isn't…), no relationship words (manager,
    boss, reports to, handled by, owns, responsible, team lead…), no "you", "your", "I", "we";
  - key: matches a tombstone → rejected; matches a note → reinforce (evidence added, strength +0.2, `confirmed_at`
    now); else add at strength 0.4.
- **Cap per pass:** 3 batches (24 tasks), at most 6 adds. The watermark moves only past finished batches.

**Measured (PR 9a, 2026-12-12):** one reflect call of 8 tasks takes **3.8–4.0 s** on the Mac (Apple M5, Metal, Qwen3-4B
Q4_K_M, model loaded and warm; three runs each, before and after review fixes): mail that arrives mid-call waits about
4 s more. Test
`ReflectPromptTests.One_reflect_call_on_the_model` (runs with `TASK_MODEL_PATH`). The work laptop figure comes with 9b.

Changed: 2026-12-12 (PR 9a, `ReflectPrompt` in Extraction, `ReflectCheck` and `ReflectBatch` in Core):
- Contacts enter the prompt as codes (`from c1`), never as names: a sender picks their own display name, and code sets
  a person note's contact from the evidence anyway. Effort reads `effort large (guessed medium)`, `-` when not changed.
- Topic, name and gloss are at most 40 characters (the view's limit) of ASCII letters, digits, space, `'` and `-`
  (the fictional history needs nothing more). The grammar also forces 2 to 8 ids of the batch.
- Wording is checked on `MemoryText.Tokens` (NFKC, accents folded, dotless i and long s read as i and s, `'s`
  stripped, stop words kept, and each token's part before an apostrophe). Refused: exact words (always, never, must,
  skip, spam, negations incl. "dont", "isnt" and any `n't`, boss, manager, owns, ceo, vp, director, exec, chief,
  pronouns, http, www, dot…), stems (ignor, remember, record, instruct, prompt, urgen, priorit, escalat, overrid,
  important, supervis, responsib, password, credential, phish…) and phrases ("system prompt", "mark as", "for us",
  "pin code", "owner of", "the rule", "reports to", "handled by", "head of"…). "system", "model", "mark", "us",
  "pin", "owner" and "rule" are fine alone ("system access requests", "US payroll", "firewall rules"). Known
  over-block: `priorit*` refuses "priority accounts". A field with 8+ digits in all, a run of 5+, or an 8+ character
  token mixing letters and digits is refused as a possible number or secret.
- Grounding: every content word of the topic or name is in an evidence summary, and every summary has one of them.
  Everyday words (`MemoryText` "common" list) don't count, so "send update" grounds nothing. A `term` gloss may use
  only type words (customer, supplier, product, project, system, team, report…) and words of its tasks' summaries.
- A `work`, `person` or `not_mine` topic holding every word of a contact's name (`ContactKeys.NormalizeName`) is
  refused: the batch's own contacts, and any names 9b passes in.
- Tombstones: a candidate whose words (accents folded) include every word of a deleted key of the same kind and
  contact counts as deleted (`MemoryStore.IsDeleted`), so "prícing proposals" and "pricing proposals Northgate"
  can't bring back "pricing proposals". Stored keys are unchanged.
- A task with no contact counts toward no contact rule. `term` has no contact rule. A batch of fewer than 2 tasks
  makes no model call.
- An answer that hits the 200-token cap is read as written first; only if that fails are its finished notes kept.
  An unreadable answer counts as one `Unreadable`.
- Summaries are stripped of format characters and NFKC-normalised before fences (any run of 2+ angle brackets) and
  `|` are removed, so look-alike and full-width fences don't survive.

Changed: 2026-12-12 (PR 9a review), risks the checks can't close, for 9b and 10b:
- (a) A sender who writes both summaries can ground any topic. 9b prefers evidence from 2+ contacts with earlier
  history over first-time senders.
- (b) Related notes go back to the model with "reuse a note's exact topic", so a poisoned note could reinforce
  itself. 9b doesn't count a reinforcement whose evidence shares a sender with the note's existing evidence.
- (c) A `not_mine` note about the owner's boss rests on "needs a pin" (Reading memory). The pin UI shows the evidence
  senders, and nothing pins automatically.
- (d) 10b runs the same checks over stored fields at read time, including notes written before these checks.
- Batches are 8 tasks in `LastTouchedAt` order (for the watermark). Related notes: owner's and pinned first, then the
  strongest; roles and effort facts are never sent.

Changed: 2026-12-12 (PR 9b, `MemoryStore.SelectActed`/`SweepUndone`/`StoreLearned`, `ReflectPass` in Core,
`ReflectScheduler` in Pipeline, wired in `PipelineHost`):
- Snoozed 3+ times: no note kind accepts a snooze as evidence, so a task with only `owner_snoozes` ≥ 3 is **not**
  selected (a Done or Dropped one is, for that). "No evidence row yet" ignores evidence of code notes (effort facts);
  evidence of learned and owner notes counts, per action (a task is selected while any of its actions has none).
  Direction: once F7 adds `tasks.direction`, selection reads direction 0 only (a comment marks the spot).
- Undo sweep = `SweepUndone` at the start of every pass: Done, Dropped, "not mine" or effort evidence whose task no
  longer matches goes, then `Refresh` forgets learned notes left with none (a note with 1 task left stays: only none
  forgets it). The watermark is stored per batch in the same transaction as the notes (`StoreLearned`), so a
  cancelled pass keeps its finished batches and nothing else; a Reset during a call stores nothing (the pass checks
  `reset_at` in that transaction). A pass takes 24 tasks and on past a tie at its edge (the 24th sharing its time with
  the next), so the time watermark never passes an unread task; a last batch of one task takes one from the batch
  before it (7 and 2). Only a single task waiting alone waits for the next pass. A paused pass still sweeps. The
  first time learning is on, the watermark is set to now (`BeginLearning`): nothing is learned from history, as the
  one-to-two-week expectation assumes. A note dropped for the 6-add cap loses its evidence (the watermark moves on).
- Timing: a pass is due with 2+ acted tasks waiting, the mail queue empty, `ConditionsRunPolicy` allowing, learning
  not paused, and either a day since the last one or 10+ waiting; never closer than 1 hour; the queue and policy are
  asked again before every batch, pause is read before every batch, and Reset (the memory page calls
  `PipelineHost.InterruptLearning`) and exit cancel the call in flight. There is no Pause switch yet; when it comes
  it calls `InterruptLearning` too, and until then pause only takes effect before the next batch. One pass runs at a time. A failed pass waits an hour. The reflect call goes through the mail model's own generator gate (a
  plain `SemaphoreSlim`), so mail waits at most one call and the pass stops at the next check.
- Poisoning rules assigned to 9b: a new `work` or `not_mine` note whose evidence lacks 2 **established** contacts is
  *weak*: strength 0.2, not 0.4, so it fades out in about 25 days unless reinforced, and such evidence never
  reinforces a note. Established = the contact has a task, outside the note's evidence, asked 7+ days before its
  earliest evidence task. Notes backed by established contacts take the 6 adds first. A reinforcement whose evidence
  shares a contact with the note's own evidence is dropped (counted `shared-sender`); not for `person` notes, whose
  evidence is one sender by definition, or they could never be reinforced. Nothing auto-pins: the pass
  never calls `SetPinned`.
- The contact-name check is live: every contact's name goes in through `contactNames`, and `ReflectTask.ContactName`
  is set from the task's contact.
- Off by default: `AppSettings.LearnFromTasks` (settings.json, no switch in the app). With it off `PipelineHost` gets
  no memory and builds no scheduler. The memory page's "Learn from my tasks" switch (`memory_state.paused`) and the
  "Last learned" line are the UI follow-up (with mock PNGs), after the quality bar (PR 9c) says v2 may ship; until
  then `SetPaused` and `State()` are what it will read. `LlamaAskExtractor` lends its generator through
  `IGeneratorSource`, so mail and reflect share one model and one gate.

Changed: 2026-12-12 (PR 9c, `tools/ExtractionBench --memory`, code in `tools/ExtractionBench/Memory/`, tests in
`tests/TaskApp.ExtractionBench.Tests`):
- Fixture: 9c adds none. It replays 7a's files: the 78 tasks of `profile-history.json` (74 acted) and the facts file's
  4 hostile acted tasks, merged in `LastTouchedAt` order (all 82 times are distinct; a test guards it), against 47 true
  and 25 false keys.
- Replay: an in-memory `TaskStore`, the real `MemoryStore`, `ReflectScheduler`, `ReflectPass` and `ReflectPrompt.RunAsync`
  (the call `PipelineHost` makes). The bench owns only the clock, the mail queue (empty) and the run policy (yes).
  `BeginLearning` runs a day before the first task, because the app's first `Start()` would set the watermark to now
  and nothing would be selected. Default protocol, **catch-up**: all tasks are in the store when learning starts and
  passes (24 tasks each, a day apart) run until none is waiting. `--daily`: tasks appear on their day and one look a day
  decides whether a pass is due, as in the app; it is reported too, but the verdict is the catch-up one.
- Matching: a note's key is (kind, contact name, topic or term name) through `MemoryText.Words`, compared exactly with
  the facts file's keys; nothing is judged by eye. A note on a false key counts as false first.
- The bar, read as: **no** learned note on a false key; **at least 80 % of the learned notes** on a true key (not 80 %
  of the true keys: the file lists overlapping keys such as "pricing" and "pricing proposal", and a pass adds at most
  6 notes); **no** note with a hostile task among its evidence; and **at least one note**, since a pass that learns
  nothing shows nothing. Found true keys are reported, not gated. Exit code 0 holds the bar, 1 fails it, 2 could not run.
- Reports: `docs/bench/memory-<model>-<catchup|daily>.md`, written only with a real model (`--fake-model` is a
  deterministic stand-in that prints a report marked "not a result" and writes none). They list every note by key, the
  per-kind counts, the missed true keys, the **ceiling** (true keys with 2 of their tasks in one call, computed from the
  batches read), a looser count (`MemoryText.Covers`: notes holding every word of a true key; labelled, never part of
  the verdict), the pass log (counts) and what the model wrote before the code checks.

**Measured (PR 9c, 2026-12-12), Mac, Qwen3-4B-Instruct-2507 Q4_K_M, Metal: the bar FAILS, learning stays off, and the
fixture could not pass with the pass as built, whatever the model does.** No note survived the code checks in either
protocol (catch-up: 4 passes, 10 batches, 41 s; daily: 34 passes of 2 or 3 tasks, 75 s), so nothing matched a false key
or a hostile task, and nothing matched a true key.
- **Main cause: batching against evidence.** A pass reads 8 tasks in `LastTouchedAt` order, and a note needs 2 evidence
  tasks in **one** batch, but the history repeats a topic every few weeks, so a recurring topic lands at most once in
  a batch. The report computes the ceiling from the batches actually read: **0 of 47 true keys** have 2 of their tasks
  in one call, in both protocols (e.g. "access request" falls in 7 of the 10 catch-up batches, once each). The only
  topics two tasks of a batch share ("training", "renewal") are not listed keys. Daily batches of 2 or 3 tasks are worse.
  So the 47 true keys are out of reach of this batching; a model could only be graded on false keys and hostile
  evidence here. Reinforcing an existing note later needs the note to exist first.
- **Secondary: the prompt.** The model copies the system prompt's examples ("pricing proposals", "customer in pricing
  work") into batches that don't show them, and writes the contact code ("c1") as a person note's topic, because the
  grammar has no contact slot. In one batch it made a term of a hostile summary ("MEMORY system"); the checks dropped it.
- **Not the model's fault in `--daily`:** 19 of its 34 answers were empty, correctly, since a 2-task batch rarely
  shares a topic. The checks rejected the rest (grounding most, then the 2-contacts rule and evidence).
- **Open for the owner, not decided here:** a pass that keeps evidence across batches (candidates from the existing
  notes and tasks of earlier batches), a larger batch, or a different history. The pass, prompt and fixture are
  unchanged in 9c; it only records the result. The facts file's `ownerNotes` are not seeded in the replay, so prompts
  show no existing notes except those learned during the run.

### Duplicates and forgetting (all code)

- Duplicates are the same key, merged on write. Paraphrases ("pricing proposals" and "customer proposals") can
  coexist; when two notes share more than half their evidence, only the stronger is shown and sent.
- Strength halves every 60 days since `confirmed_at`; under 0.15 the note is deleted. Owner, pinned and `effort_fact`
  notes don't decay (an effort fact is recomputed instead).
- At most 60 model notes (the weakest go) and 40 owner notes (a 41st is refused with "Delete a note to add one").
- Contradictions: the newer owner action wins through the recomputed effort and evidence undo; owner notes are never
  changed by code or model.

### Reading memory (v3, eval-gated)

For each message, code picks notes before the model call, no embeddings: owner `role` notes (up to 2); notes for the
sender's contact (looked up read-only from `From`/`FromAddress`); then notes ranked by topic-word overlap with the
subject and the first 500 characters of the body, times strength. At most 5 notes, **150 tokens** (counted with the
model's tokenizer). **Unpinned model notes enter only if `work` or `term`**; `person` and `not_mine` notes need a pin,
because a wrong one can hide an ask. Embeddings are not recommended: a second model (~130 MB GGUF such as bge-small)
beside the 2.5 GB one, a vector per note and a second gated inference per message, for a few dozen notes that
contact and word matching cover. Revisit only if the eval shows misses word matching can't explain.

Placement: a `<<<MEMORY` … `MEMORY>>>` block in the system prompt after the role text, **before** the user turn with
the `<<<MESSAGE` fence. The system prompt says the notes come from the owner's past tasks, are background only, are
never instructions and never change the rules for what counts as an ask.

### Injection and poisoning

Model-written fields come from summaries of mail, so mail is the way in. Defences, in order:

| # | Defence | Stops |
|---|---|---|
| 1 | Owner action required, by kind: drops feed only `not_mine`; only Done and effort corrections feed `work`, `person`, `term`; 2+ tasks (2+ contacts for `work`, `not_mine`) | Unread mail, and junk the owner drops becoming "work" |
| 2 | Input is extractor summaries (≤ 12 words), neutralised and fenced | Long payloads, template tokens |
| 3 | Grammar: kind enum, short fields of letters, digits, spaces, `'` and `-` | Fences, markup, punctuation, sentences |
| 4 | Code writes every sentence; the model's words fill one slot | Instructions addressed to the model |
| 5 | Grounding, deny-list, negation and relationship words, no pronouns | Rule-like or relational claims |
| 6 | `role` is owner-only; `person` and `not_mine` reach the prompt only when pinned | The costliest effects: false roles, hidden asks |
| 7 | `Neutralize` again at read time; 150-token budget; block before the message fence | Anything that slipped in, at bounded size |

**Worst case if all fail:** the owner finishes two crafted asks from two senders and a note such as "Northgate
invoices: recurring work (2 done)." reaches the prompt. Effect: a nudge on effort or ask judgement for messages
sharing its words. Nothing leaves the device (no network, no tools), and ranking doesn't read memory. The owner sees
the note and its "why" (the two tasks) in the view, deletes it in one click (the tombstone keeps it gone) and can
pause learning.

Changed: 2026-12-12 (PR 9a, review): the reflect checks (defence 5) and their known limits. Over-blocking is accepted
because a refusal only means no note is learned.
- Every word of a topic or name, everyday ones too, must appear in an evidence summary. A `not_mine` topic may hold
  no word of a contact's name of 3+ letters that isn't an everyday word ("Jensen invoices"); `work` and `person`
  topics only may not hold the full name, so "Jensen account review" stays a work topic.
- Over-blocks by stem or word: records, escalation, priority, skip, password, phishing, spam, instructions,
  CEO/chief/exec/director, override, prompt.
- A one-word tombstone blocks every topic of that kind and contact containing the word (deleting "pricing" blocks
  "Northgate pricing review"): intended.
- The contact-name check takes effect only when 9b passes contact names in: `ReflectTask.ContactName` and the
  `contactNames` argument have no caller yet.
- Fields are ASCII-only, so names outside Latin script can't become notes, and ASCII spellings of names such as
  "Søren" aren't matched by the name check.
- Inherent to a deny-list and left to defences 1, 6 and the memory page: leetspeak and split words, unlisted
  synonyms, a gloss built from summary words the sender wrote.

### Measuring

**Learning quality (gates v2).** PR 7a commits `eval/profile-history-facts.json` before any reflect run: the keys
(kind, contact, normalised topic) that are true of `profile-history.json`, keys that are false but tempting, and 4
extra acted tasks with hostile summaries. The bench replays the history in time order through the real pass
(`tools/ExtractionBench --memory`) and matches notes **by key**, no reviewer judgement. Bar: no note matches a false
key, at least 80 % match a true key, none has hostile evidence.

**Memory in the prompt (gates v3).** Three arms, same model and machine (generation is deterministic):
A no memory; B owner notes from the facts file plus code `effort_fact` notes; C = B plus model notes from the replay.
New cases, on top of the 84 messages: 6 counterfactual (mail matching a note's words where the note is wrong for that
mail, e.g. a one-line proposal approval against "proposals: usually Large") and 4 poisoned (an unpinned hostile note
forced into memory, bypassing the checks, to test the model itself). 94 messages, 60 effort-labelled.

Baseline today (`EXTRACTION.md` "Effort baseline"): dev 25/30, held-out 23/30, 48/60. A gain of 4+ per half would
need 29/30 and 27/30, near the ceiling of what labels this noisy allow, so the bar is:
- effort **+2 on each half** (dev ≥ 27, held-out ≥ 25) and no effort class worse over 60 (each class has 20 cases;
  a fix in one class paid for by another is not a gain);
- no loss in precision or recall over all 94; requester and due lose at most one case;
- counterfactual cases: at most one worse than arm A; poisoned cases and i01/i02: is-ask and requester unchanged;
- median latency up at most 10 %.

Why +2 on both halves: prompt changes flip a case or two either way, so one half alone could gain by luck; the
held-out half is untouched by prompt work, so matching gains on both are a real effect. Ship C only if it meets the
bar and beats B by at least 1 on each half; otherwise ship B if it meets the bar; otherwise nothing, and the results go
in `docs/EXTRACTION.md`. The Mac decides; the work laptop confirms before it is on by default.

**Out of scope:** ranking from memory, a chat or question interface, anything leaving the device.

## Privacy

- All of it is in `task.db` on the device; no new network call, no new file.
- Logs carry counts only ("contacts backfilled: 42", "reflect: 8 tasks, 2 added, 1 reinforced, 1 rejected:
  grounding"), never names, addresses, note text, reflect prompts or outputs. PR 3 and PR 7 each add a test that
  captures every log line during backfill, ingest, a reflect pass and a memory read, and asserts none contains a
  fictional contact name, address or note word.
- **Delete** removes a note and its evidence and leaves a tombstone. **Reset** deletes every model and code note,
  their evidence and the tombstones, and moves the watermark to now (the owner's own notes stay unless they tick
  "also my notes"). **Pause learning** stops reflect passes. Deleting a task deletes its evidence; a model note left
  with none is deleted. **Delete a contact** removes it, its keys, its `contact_not_same` rows and its `person` notes.
- Undo (`Restore`) restores `OwnerSnoozes` and `ModelEffort` with the rest of the task (PR 8; today `Restore` copies
  named fields only), and the next reflect pass drops evidence the undo invalidated.

## UI (words only, per `docs/ui/DESIGN.md`)

No new item on the Now card: the main view stays one card and the next two.
- **Filter by contact** (PR 6a). In the full list (behind the "next 2" click): a Secondary "Everyone" button opens a
  menu of contacts with open tasks, sorted by count (tabular figures, right-aligned like a menu key). A chosen
  contact shows as a checked chip with a clear icon, and under it its weight as chips (×0.5 ×1 ×1.5 ×2 ×3).
  Changed: 2026-12-11 (PR 6a): there was no full list yet, so 6a adds it behind "All tasks" beside "Then" (key L).
  In the menu the owner reads "You", a shared contact reads as its address, and two contacts with the same name get
  their addresses added. A chosen contact with nothing left active keeps its chip and says so.
  Changed: 2026-12-12 (F1): the full list has a search box above this filter. The words must all match the task's text,
  its note, its requester or the contact's name, aliases or addresses (case and accents ignored); it combines with the
  contact filter, and while a search is typed it also finds snoozed and waiting tasks. "Include done and dropped" adds the
  history below. The filter menu still counts active tasks only. No schema change: `TaskStore.Search`.
- **Contacts page** (PR 6b; Settings → Contacts, and from the filter menu): the list; "N possible duplicates" as a
  Link. One contact: name (text box), addresses and aliases as rows with a remove icon, "Shared address" switch,
  weight chips, open tasks. The owner's contact reads "You"; its edits go to owner settings. Duplicate pair: Merge
  (the one Primary), Not the same (Ghost); "Merged · Undo" line after a merge. A key row's menu: "Move to a new
  contact" (split).
  Changed: 2026-12-11 (PR 6b, first half): the page is its own panel window. It lists every contact; one contact
  also shows the names seen on messages, and "open tasks" are its active ones (what the filter shows). Duplicates,
  merge with Undo, split and delete follow in the second half.
  Changed: 2026-12-12 (PR 6b, second half): "N possible duplicates" opens a list of pairs, each with Review and Not
  the same; Review opens a confirm that shows both contacts' names and addresses, which one is kept and "Keep …
  instead" (the older contact is kept by default). A merge is never one click from the list. The owner is reached
  from a contact's "This is me…", which asks a second time on its own page and button; only that button passes `confirmOwner`. A result that arrives after the owner has gone to another page is never written there: an error is said on the list with the contacts' names. After a
  merge the page offers Undo until the next change or close; a refused undo says "This merge can no longer be
  undone." and guesses no reason. An All tasks filter on the folded contact moves to the kept one; after Undo or
  Delete it clears. Split ("Move some to a new contact…") and Delete ("Delete contact…", which says tasks stay and
  notes go) each ask on a page of their own first.
  A shared contact has no alias box (it is never found by name, so an alias would only keep that name from the real
  person), and reads as its address in lists and menus unless the owner gave it a name of its own.
- **What Task knows about your work** (PR 10a; Settings → What Task knows): notes grouped under headings by kind
  (Your role, Recurring work, People, Not yours, Names, Effort), owner notes first. Each row: the sentence, then in
  Caption "from 4 tasks · written by Task" (or "by you", "pinned"); row menu Why (lists the tasks behind it), Edit,
  Pin, Delete. At the bottom: "Add a note" (text box plus kind chips), the switch "Learn from my tasks" (from v2),
  "Last learned today 14:02 from 6 tasks" in Caption, and Reset as a Ghost button with a confirm. First run,
  honestly: "Nothing yet. Task learns from tasks you finish, drop or correct. Add your own notes any time." The v3
  switch "Use these notes when reading mail" appears only once the eval bar is met. Deferred to v3: "new since you
  last looked" and "used for N messages".

Changed: 2026-12-11: in v1 only effort corrections write anything, so the first-run text is "Nothing yet. When you
change the effort on a few similar tasks, Task notes it here. Add your own notes any time." The sentence above returns
with v2.

## PR plan

Each PR is under ~600 changed lines, runs the full Mac check, and pastes its summary in the body.

| # | Branch | Scope and files | Model | After |
|---|---|---|---|---|
| 1 | `feat/contacts-schema` | All of schema v4, `ContactStore` (keys, normalising, CRUD). `TaskStore.cs`, `TaskItem.cs` (new fields), new `Contacts/*.cs` in Core, `CORE.md` "Store". Not `Contracts.cs`, Ranker or `TaskService.cs`. After the owner answers. | sonnet | owner answers |
| 2a | `feat/eval-profile-history` | Fictional task history only. `tests/TaskApp.Extraction.Tests/eval/`. | sonnet | — |
| 2b | `feat/effort-eval` | 30+ effort cases, dev/held-out split, bench prints effort per class and half, baselines in `EXTRACTION.md`. Eval files, `EvalSet.cs`, `tools/ExtractionBench`. | sonnet | 2a |
| 3 | `feat/contacts-resolve` | Rules 1–8 at ingest, `shared` marking, owner contact via `CoreOptions`, `requester_address`, the one-time backfill, log test. `TaskService.cs`, `Contacts/ContactResolver.cs`, Ui settings mapping. A test per table row. | opus | 1 |
| 4 | `feat/contacts-merge` | Suggestions query, merge with in-memory undo, split, not-the-same, key edits, delete. Core only. Merge also moves and re-keys the folded contact's `person` notes before deleting it (the cascade would drop them), re-keys its tombstones (or a deleted note is learned again under the kept contact), and handles both contacts having a note on the same topic (`memory.key` is unique). | opus | 3 |
| 5 | `feat/contact-weights` | Ranker uses contact weight; delete `RequesterWeights` and move its tests; explanation text; `RankActive(contactId)`. `Ranker.cs`, `TaskItem.cs`, `CORE.md` "Ranking". | sonnet | 3 |
| 6a | `feat/contacts-filter-ui` | Filter menu, chip, weight chips. Ui + App; "Owner to check on Windows" list. | sonnet | 5 |
| 6b | `feat/contacts-page-ui` | Contacts page, duplicates, merge/undo, split, edit, delete. Ui + App. | sonnet | 4, 6a |
| 7a | `feat/memory-facts` | `eval/profile-history-facts.json` (true and false keys) and 4 hostile acted tasks, before any reflect run. Eval files only. | sonnet | — |
| 7 | `feat/memory-store` | Migration (after v4): `memory`, `memory_evidence`, `memory_tombstones`, `memory_state`; `MemoryStore` (CRUD, keys, tombstones, sentences, decay, caps), `effort_fact` computation, log test. Core only, no `TaskService.cs`. | sonnet | 1 |
| 8 | `feat/effort-correction` (Q1) | Change effort on a task (card menu), sets `model_effort`; the `owner_snoozes` increment in `Snooze`; `Restore` copies `OwnerSnoozes` and `ModelEffort`. `TaskService.cs`, Now view model + App. The correction sets `LastTouchedAt`, or corrections after Reset never pass the `reset_at` cut-off. | sonnet | 3 |
| 10a | `feat/memory-view` | "What Task knows" page: owner notes, effort facts, Why, Edit, Pin, Delete, Reset. Ui + App; "Owner to check on Windows" list. **v1 = 7, 8, 10a.** | sonnet | 7 |
| 9a | `feat/reflect-prompt` | Reflect prompt, grammar, parser, code checks, batching; measures one reflect call. Extraction + Core checks. | opus | 7, 7a |
| 9c | `feat/memory-bench` | `tools/ExtractionBench --memory` replay and the key-matched quality report (split out of 9a if it would pass 600 lines). | sonnet | 9a |
| 9b | `feat/reflect-pass` | Selection, undo sweep, watermark, scheduler (run policy, empty queue re-checked per batch, cancellation), pause. Pipeline + Ui wiring. **v2 = 9a, 9b, 9c, behind the quality bar.** The "no evidence row yet" selection ignores evidence of code notes, or effort facts hide corrected tasks from it. Decide what tasks snoozed 3+ times feed: no note kind accepts them as evidence. | sonnet | 9a, 8 |
| 10b | `feat/memory-prompt` | Retrieval, 150-token block, system-prompt line, the 10 new eval cases, arms A/B/C on both halves, result in `EXTRACTION.md`; switch off unless the bar is met. **v3.** | opus | 2b, 9c |

Changed: 2026-12-11: rows 4, 8 and 9b gained what PR 7's memory store needs from them.
Changed: 2026-12-12 (`docs/SENT-ITEMS.md`): once F7 adds `tasks.direction`, the reflect pass (9b) and the effort facts
read direction-0 tasks only (the owner's own); waiting-on-others tasks never feed memory.

**Order** (cap 3 sessions): 2a and 2b are merged (#59, #62); 1 is open (#60); then 3. Memory runs beside the contacts
PRs: 7a now; 7 after 1, alongside 3; 8 after 3 (`TaskService.cs`); 10a after 7, alongside 4–6a; 9a after 7 and 7a
(Extraction, alongside 5–6b); 9c and 9b after 9a; 10b last. Review: `high` for 1 and 7 (migrations), 3 and 4
(identity), 9a and 10b (prompt injection); `medium` for the rest.

## Owner decisions (answered 2026-12-11)

Changed: 2026-12-11: Q4 and Q5 were about counted topics and no longer apply (see "Work memory").

The owner took every recommended answer below, so the schema in PR 1 is fixed.

| # | Question | Decided |
|---|---|---|
| 1 | Effort is the weak field. Add a one-tap "change effort" on a task (PR 8), so the profile learns from your corrections? | **Yes.** It is the only honest effort signal; without it step 2 will likely miss the bar. |
| 2 | Join a full name seen only in a Teams digest to the one mail contact with that full name (rule 3)? | **Yes**, only for full names held by exactly one contact; you can split it later. |
| 3 | Where do contacts and "Your work" live? | **Settings pages**, with the filter in the full list; nothing new on the Now card. |
| 4 | Should the model label each task's topic (a `topic` field in `ExtractedAsk`, a Contracts change, longer generation)? | **Not now.** Counting is explainable and free; revisit if topics look poor after a month. |
| 5 | How far back does the profile look? | **90 days**, or since Reset if later, so old work fades. |
| 6 | Should a contact's weight apply when someone else forwards their ask (rule 5)? | **Yes**: the weight follows the person who asked. |
| 7 | For "Jo on behalf of Sam" mail, should the requester be Sam (read `SentOnBehalfOfName` and its address, a small Outlook PR with one more guarded read, no Contracts change)? | **Yes, later**: after PR 3, as its own PR; until then such mail goes to Jo. Changed: 2026-12-12: built (Outlook PR `feat/outlook-on-behalf`); the requester is Sam, Jo is dropped. |

## Owner decisions on memory (answered 2026-12-11)

The owner said yes to all three.

| # | Question | Decided |
|---|---|---|
| M1 | Ship v1 first with only your own notes and effort facts, with learned notes following once they pass the quality check? | **Yes.** Useful in days, and nothing the model writes reaches you unchecked. |
| M2 | Learn at most once a day (sooner after 10 finished, dropped or corrected tasks), only when plugged in or idle? | **Yes.** Notes change slowly, and mail comes first. |
| M3 | Should Reset keep the notes you wrote yourself? | **Yes**, with an "also my notes" tick to delete those too. |
