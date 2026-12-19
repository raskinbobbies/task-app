# Task and Microsoft 365 Copilot: the clipboard bridge (F11, F12)

Owner decision (2026-12-14): use the owner's Microsoft 365 Copilot on the work laptop together with Task, **through the
clipboard only**. Copilot sees what Task can't (Teams chats with previews off, meeting transcripts, files, mail in
folders Task doesn't read). Task never calls it. The owner copies a prompt out of Task, runs it in Copilot, and pastes
the answer back into Task. Design note, read at main `b95781c`; the prompts and link check are code since F11b-1,
the parser since F11b-2.

## The rule

- Task still sends nothing. It calls no Copilot, Graph, Microsoft or other cloud API, runs no Copilot Studio agent,
  and never drives the Copilot UI (no UI Automation, no keystrokes, no browser control).
- Task writes to the clipboard only when the owner presses a **Copy for Copilot** button, and the page shows the exact
  text first. It reads the clipboard only when the owner presses **Paste from Copilot** (or Ctrl+V on that page).
- Task's own clipboard writes opt out of clipboard history and cloud clipboard sync: the data object carries
  `ExcludeClipboardContentFromMonitorProcessing`, `CanIncludeInClipboardHistory` = 0 and `CanUploadToCloudClipboard`
  = 0 (one helper, `PrivateClipboard.SetText`, in `TaskApp.App`; F11d). What the owner copies out of Copilot is
  Copilot's clipboard write, not Task's; see open question 8.
- What comes back is untrusted, like mail: Copilot read mail written by others, so an answer can carry injected text
  or links. Pasted text is parsed by code (no model), proposed to the owner, and never acted on by itself. Imported
  summaries that later reach the local model (draft reply's `Task:` line, Reflect) are fenced like any mail-derived
  summary.
- A copied prompt carries task data (summaries, names, subjects, the owner's note) into the employer's Microsoft 365
  tenant. That happens by the owner's action (Copy, then paste into Copilot), never by Task, and only into the
  employer-approved assistant that already holds that mail and chat.
- Task never opens a Copilot URL with a prefilled prompt (`?q=`, `?prompt=` or any deep link that carries text), and
  never reads Copilot's or Microsoft 365's local files, caches, logs or databases (Office, Teams, Edge or WebView2
  profiles).
- Links from Copilot (`LinkCheck`, Core, F11b; the confirm step and Settings row in F11d): the link is parsed as a
  `Uri`, and only `Uri.Host` is checked (so `https://teams.microsoft.com@evil.example/` or a userinfo, port or IDN
  trick fails). It must be `https`, with no `\` anywhere (.NET reads `https:\\host` as `https://host`), no
  userinfo, default port, an ASCII host (punycode `xn--` labels are refused), and the host must equal one of
  `outlook.office.com`, `outlook.office365.com`, `outlook.cloud.microsoft`, `teams.microsoft.com`,
  `teams.cloud.microsoft`, or the owner's own SharePoint hosts (`<tenant>.sharepoint.com` and
  `<tenant>-my.sharepoint.com`). The tenant is never guessed from `*.sharepoint.com`: the first time a paste holds a
  SharePoint link, the page asks "Is <host> your company's SharePoint?" and only a Yes stores it
  (`AppSettings.CopilotTenantHosts`, changeable in Settings > Mail & data). Every Open button shows the host under it
  ("opens teams.microsoft.com"); a click hands the link to the owner's browser. Any other link shows as plain text
  and is never opened. Task fetches nothing.
- A link that won't open is logged as the failure's type and Windows error code only (`LinkOpenException`), never the
  link: Windows' own message names it in full.
- A busy clipboard is retried for about a second in all (`BusyClipboard`), because it runs on the window's thread.
- For F11d: Open hands the browser `uri.AbsoluteUri` from `LinkCheck`'s parse, never the pasted text, and the card
  shows the full link, not only the host. A host check can't stop an open redirect on an allowed host (a Microsoft
  page that forwards to another site), so the owner must be able to see where the link really points.

The matching edit to the hard rules is in `docs/PLAN.md` (this PR).

## Ruled out

- **Copilot Studio agents, declarative agents, plugins, message extensions, Graph connectors**: they put Task's data
  or code into the tenant, need admin consent, and make Task a cloud participant.
- **Any API call**: Microsoft Graph (mail, Teams, `copilot` endpoints), the Copilot retrieval API, EWS, Power Automate.
- **Automating the Copilot UI**: sending keys, UI Automation, WebView2 or a browser driven by Task, reading the
  Copilot window's text. The owner runs every prompt by hand.
- **Watching the clipboard**: Task never polls or listens for clipboard changes (no `AddClipboardFormatListener`).
- **Prefilled Copilot links and local Copilot data**: no `?q=` style deep link that starts Copilot with Task's text,
  and no reading of Copilot's or Microsoft 365's files and caches on disk.

## F11: import from Copilot

### What the owner does

1. Now's header menu (`Icon.More`: Add a task, End of day, Settings) gets one row, **From Copilot…**, under Add a task.
   It opens the **From Copilot** page (a page like task detail, with Back). Nothing on Now changes: no list, no new
   button. While proposals wait, the row reads **From Copilot (3 to look at)**.
2. The page, before a paste: a **Since** date (default: the day of the last import; the first time, 7 days back; at
   most 14 days back, so Copilot's answer isn't cut off), the prompt in a read-only box, **Copy for Copilot**
   (primary), then **Paste from Copilot**.
3. The owner runs the prompt in Copilot, copies the whole answer (Copilot's copy button, or select all and Ctrl+C) and
   presses Paste from Copilot.
4. The page shows one summary line ("Copilot found 10: 5 new, 2 look like tasks you have, 2 already in Task, 1 like one you dismissed") and then
   the proposals **one at a time**, like morning triage: a card with the summary, "from Sam · Teams · asked Tue 8 Dec ·
   due Fri", the link (Open in Teams / Open in Outlook / Open, when allowed), and the actions:
   - **Keep**: a new task, `State.Active` (the page is the triage).
   - **Same as "…"** (only when a match was found, with the matched task's summary): the Copilot item joins that task
     (below), no new task.
   - **Dismiss**: gone, and the same item isn't proposed again.
   - A Ghost **Stop for now** leaves the rest waiting; they stay until decided (the header row counts them).
     **Dismiss the rest** is in the page's footer.
5. Lines Task couldn't read show after the last proposal, in one collapsed "2 lines Task couldn't read" row: each raw
   line (cut to 300 characters) with **Add as task** (opens Add a task with the line as text, for the owner to edit)
   and **Ignore**. Nothing is dropped without the owner seeing it.

Never auto-added: no Copilot item becomes a task without Keep, Same as, or Add as task.

### The import prompt (exact text)

`{SINCE}` is the date written as `Monday 7 December 2026 (2026-12-07)` in English, whatever the PC's culture, so
Copilot can't misread it.

```text
List everything I was asked to do, or said I would do, since {SINCE}, that date included. Look only in my Teams chats and channel messages, and in my meetings: transcripts, recaps and meeting chats. Leave out my email, things that are already done, things only other people were asked to do, and automated messages.

Answer with one line per item, in this exact format:
TASK | due | from | email | source | asked | what | link

due: the deadline as YYYY-MM-DD, or none
from: the full name of the person who asked, or me if I offered it myself
email: the person's work email address if known, or -
source: teams or meeting
asked: the date it was asked or promised, as YYYY-MM-DD
what: what I need to do, in one short sentence that starts with a verb, without the | character
link: the plain web link to that Teams message or meeting, or none

Put all the lines in one code block. The last line inside that code block must be END TASKS and the number of TASK lines, for example END TASKS 7. If there is nothing, the code block holds only END TASKS 0. No table, no headings, no notes and no citations inside the code block.
```

Teams and meetings only, not email (owner, 2026-12-14): Task already reads the owner's mail, and Copilot splits one
email into 2 or 3 items, so mail items come back as near-duplicates of tasks Task has. A line whose `source` is still
`email` (Copilot may return one) is read, not dropped, with `CopilotSource.Email`; F11c proposes it like any other
item, de-dup included, and the card marks it "Copilot found this in mail" (`CopilotProposal.InMail`), so nothing
disappears unseen.

`END TASKS` goes inside the block because Copilot's copy button on a code block copies only the block: a count line
after it would be lost and every paste would look cut off.

Why this shape: `TASK |` marks the lines Task reads, so chatter before and after is easy to skip; the code block keeps
Copilot from rendering links, bold text or citation superscripts inside the lines and survives its copy button as
plain text; `what` sits second to last so a `|` that slips into it, or a link holding one, can still be split; `END
TASKS n` shows when the answer was cut off.

### What the real answer looked like (owner's run, 2026-12-14)

Copilot app, the old mail-and-Teams prompt, 7 days: 13 items. The scrubbed answer is the fixture
`tests/TaskApp.Core.Tests/Copilot/Fixtures/owner-2026-12-14.txt` (F11b-2).

- Every `link` was `none`: the Copilot app gives no links, so de-dup can't rely on them (step 3 carries it).
- `END TASKS 12` for 13 lines: Copilot miscounts. A mismatch never drops lines; the page notes it.
- The answer was only the lines: no visible chatter, no table, no citations.
- `what` is often long (20+ words) and holds product names and accented names (a four-part Spanish name with an
  accent), so `what` is cut at 300 characters, not at the 80 of a capture.
- Only some of the owner's meetings are transcribed, so recaps and meeting chat matter.
- Clipboard history (Win+V) is on. Task's own copies opt out (F11d); Copilot's copy button doesn't, so the answer the
  owner copies lands in clipboard history.

### Parsing (`CopilotAnswer.Parse`, Core, pure, no model)

Input: the pasted text. Output: items, unreadable lines, the `END TASKS` count (or none) and notes for the page.

1. **Clean.** CRLF and CR to LF, and U+2028, U+2029 and NEL to a line break; NBSP, narrow NBSP and other Unicode
   spaces to a space; zero-width characters removed; full-width `｜`, box `│` and `¦` to `|`; smart quotes to plain.
   Code fences (```` ``` ````, `~~~`) are dropped as lines. More than 200 KB: refused with a message ("That's more than
   Task reads from one answer").
2. **Unwrap each line.** Strip in a loop: leading `>`, bullets (`-`, `*`, `•`, `1.`, `1)`), Markdown emphasis
   (`**`, `__`, backticks) around the whole line or a field, a leading and a trailing `|` (a Markdown table row), and
   spaces.
3. **Candidates.** A header line (at least two fields after the first are column names: `due`, `from`, `What`…,
   or the only one is; and none is a date or `none`, so a real line whose `from` is "Requester" is still read) is skipped, so an echoed prompt or a table's header isn't read as an item, even with columns
   Task doesn't know (`Notes`). A line is a candidate when, after unwrapping, it starts with `TASK` (any case)
   followed by `|` or a tab. Not `:`: chatter such as "Task: here's what I found" would become a candidate, fail,
   and block the table fallback. A tab-separated line (a table copied as rich text) is split on tabs instead of `|`.
4. **Table fallback.** When there are no candidates, or every candidate has fewer than 6 fields (Copilot's own
   `| Task | Owner | Due |` header starts with "Task"), but the paste holds a Markdown table whose header row names at
   least `what` (or `task`, `action`) and one of `from`/`due` (or `requester`, `asked by`, `deadline`), its rows are read by header name, and the page says
   "Copilot answered with a table; Task read it by its column names." The separator row (`|---|`) is skipped, and
   `\|` in a cell is a literal `|`.
5. **Fields.** Split on `|`, trim. Both the 8-column format (`TASK | due | from | email | source | asked | what | link`)
   and the legacy 7-column format (`TASK | due | from | source | asked | what | link`) are read: when fields 5 and 6
   are a valid `source` and `asked` date (or `none` with a known source), field 4 is `email`, fields 5 and 6 are
   `source` and `asked`, and `what` starts at field 7; otherwise fields 4 and 5 are `source` and `asked` and `what`
   starts at field 6. When there is no link field (`what` is the last field), `link` is null. With a link field or
   more, the link starts at the first field after `what` that is a URL (with no spaces) or a Markdown link (a link may
   hold `|`), else it is the last field, and it ends before the next such field (two links: the first is kept); `what`
   is everything between, joined with ` | `.
   The link part never joins `what`: what isn't a usable link (`javascript:`, plain words) is dropped.
   Fewer than 6 fields: unreadable ("too few parts").
6. **Field rules.**
   - `what`: citation markers (`[1]`, `[^2]`, superscript digits) and Markdown link syntax removed (the link text
     stays), cut to 300 characters (`CopilotAnswer.WhatLength`). Empty or `none`: unreadable.
   - `due`: `YYYY-MM-DD` gives 23:59:59 local on that day (the `ExtractedAsk.DueAt` rule; the parser keeps the date
     and `CopilotItem.DueAt(zone)` applies it). `none`, `n/a`, `-`, empty: no due date. Anything else (`Friday`,
     `16/12`, `EOD`): no due date, and the card shows "Copilot said due: Friday" so the owner can set it on the task
     page. No guessing at day/month order.
   - `from`: `me`, `myself`, `I`, or one of the owner's names or aliases (`CoreOptions.OwnerName`, `OwnerAliases`):
     the owner (`ContactResolver.Self`), so the item is a promise. Else a name, cut to 100 characters; an address in
     `<…>` is kept as `FromAddress`.
   - `email` (optional 8-column format): plain or `<…>` email address (`name@acme.example` with non-empty local part
     and domain containing `.`) is kept as `FromAddress`; `-`, `none`, empty, or any non-email token becomes null
     without failing the line.
   - `source`: `email`/`mail`/`outlook`, `teams`/`chat`/`channel`, `meeting`/`transcript`/`recap`; anything else is
     `other`, still readable unless `asked` isn't a date either (below). `email` is read (see the prompt above).
   - `asked`: `YYYY-MM-DD`; empty or `none` gives null (F11c uses the paste time), and the card shows no "asked"
     date.
   - **Shifted fields**: a line whose `asked` is neither a date nor empty, or is empty while `source` is unknown, is
     unreadable ("parts out of place"): a missing or extra field has moved everything, and `what` would be the wrong
     text (`TASK | none | A | teams | Send the deck | none` would read `what` = `none`).
   - `link`: a citation marker is looked up in the paste's reference list (lines like `[1]: https://…`,
     `[1] Title https://…`, `1. Title - https://…`, `[1](https://…)` anywhere after the last TASK line); a Markdown
     link gives its URL; `<url>` loses its brackets; not found or `none`: no link. A link is kept only when it passes
     `LinkCheck`'s shape rules (`https`, no userinfo, port or `\`, ASCII host, under 2,000 characters); the host
     list is checked on the page.
7. **Same item twice in one paste** (same folded `from` + `what`): one item. The same link alone is not the same item:
   the actions of one meeting share its recap link, so the de-dup below compares their words.
8. **Count check.** `END TASKS n` (text after n, such as `(one task)`, is ignored; more than 9 digits is no count)
   present and n differs from the lines read (items, unreadable lines and a repeated line each count; a header line
   doesn't): the page says "Copilot said 14, Task read 12." No `END TASKS` line and at least one item: "Copilot's
   answer may be cut off. Try a shorter range." `END TASKS 0` and nothing else: "Copilot found nothing since <date>."
9. **No candidates and no table:** "Task found no TASK lines. Copy Copilot's whole answer, or copy the prompt again."
   Nothing else happens (no proposals, no unreadable list: the paste was probably something else).

The raw paste is never stored. Proposals keep their parsed fields; unreadable lines keep their raw text until the
owner adds or ignores them.

### Storing an imported item

New `SourceKind.Copilot` (see "Contracts" below). An item the owner keeps goes through the existing ingest, so the
contact, ranking, history and search paths need no new code: Core builds a `SourceMessage` (`Kind = Copilot`,
`SourceId` = the item key, `From`/`FromAddress` from the line, `To`/`Cc` empty, `Subject` empty, `Body` = the `what`
text, `ReceivedAt` = asked, `ConversationId` null) and an `ExtractedAsk` (`IsAsk` true, `Summary` = what, `Requester`
= from, `DueAt`, `Effort.Unknown`, `Confidence` 1.0) and ingests it, then sets `State.Active`. A promise (`from` =
me) gets the owner as requester, like a quick capture.

- **Cause.** `IngestCore` saves a new task with `TaskEventCause.Mail` (`TaskService.cs`, the `Save(task, …)` after
  `WithContact`). A kept Copilot item is the owner's act, so F11c's Core call (`KeepProposal`) passes the cause
  through: `IngestCore` gets an optional `cause` parameter (default `Mail`, so mail is unchanged) and Keep passes
  `Owner`. The history then reads "added by you" with the source "via Copilot".
- **Contact.** `ContactResolver.Resolve` uses `FromAddress` for `SourceKind.Copilot` as well as `SourceKind.Email`,
  so when Copilot returns a valid email address and the owner keeps the proposal, the task stores `RequesterAddress`
  and `ContactStore` creates or links the contact with both its name and `ContactKeyKind.Address` key (enabling
  email-domain company grouping in Contacts). When no email is given, it resolves by name only as before; a promise
  (`me`) gets no contact.

**Item key** (the stored source id): `copilot:` + a SHA-256 (first 16 hex) of folded `from` + `|` + folded `what`, plus
`|` + the asked date only when `asked` parsed (never the paste time, which would make every paste a new key). With a
link: `copilot:` + the normalised link + `#what-` + the hash of `from` and `what` (no date), so two actions from one
meeting have two keys. Until 2026-12-15 the key was the link alone; stored items keep that key and de-dup still reads it
(step 1). Copilot rewords `what` between runs, so the key alone can't make
a dismissal stick; de-dup step 3 also runs against proposals (below). Link normalising: lower-case scheme and host,
drop the fragment, keep the path, keep only the query parameters that name the item (`ItemID`, `itemid`, `id`,
`messageId`, `threadId`, `meetingId`) sorted; drop the rest (`exvsurl`, `viewmodel`, `tenantId`, `context`, tracking).

On a Copilot task: no "Open in Outlook" (Task has no entry id for it) and no "Draft a reply" (that row is
`SourceKind.Email` only); the link opens in the browser when allowed. The "asked" line reads "from Sam · via Copilot".

### De-duplication (before anything is proposed)

In order; the first that hits decides.

1. **Already in Task by key.** `TaskStore.FindBySourceId(key)` finds a task (open or closed): not proposed; counted in
   "already in Task". A dismissed key (proposals table, below), or one a dismissed card absorbed, is skipped the same
   way. So is a line with the **same link**, the same person and the **same text** after folding as a task or a dismissed
   proposal. An item stored under the link alone (the old key) counts on the same text whatever the person, so a decided
   one never comes back; a waiting one needs the same person, and the line refreshes it.
   Same link and person but text that is only **like** it (the same-thing test of step 3): never skipped, because one
   meeting can give two like tasks. It gets a card: **Same as "…"** for a task, "Like one you dismissed" for a dismissed
   item, and it joins a waiting card. This match comes before step 3's own (until 2026-12-15 such a line was skipped).
   On the same link, "same person" compares names by words also when one side or both have a contact (Keep makes one,
   Copilot may write "Avery" next time, and "Avery" can have a contact of its own), and two missing names (empty, `-`,
   `none`) are the same person. Two different contacts are the same person when their names are (the name rule below,
   so "Avery Quinn" and "Avery Q." are, "Avery Q." and "Avery S." are not).
2. **Already proposed.** A pending proposal with the same key: the newer line replaces its fields (Copilot may have
   a due date now), no second card. A key the card absorbed (3b) only fills what the card lacks and adds to
   `also_said` what differs, as a joining line does.
3. **Looks like one you've seen.** The same-person and same-thing test below, run against, in this order:
   (b) **pending** proposals first: the line **joins** that card (counted in "joins a card waiting here"). The card
       keeps its key and text; the line only fills what it lacks (a due date, an asked date, a link, an address), and
       of two due dates the earlier wins; what Copilot said instead of a date ("Friday") stays next to a date a line
       gave only when it names that date's weekday. A line with another link is said with it ("(link …)"). The card's own line again (step 2) takes its newer
       fields, its due date as given (a later one too), and keeps what joined lines gave where it has none. The line's key is kept on the card (`absorbed`). Its text, when it differs, is kept too (`also_said`,
       `CopilotProposal.AlsoSaid`), with its person and due date where those differ from the card's ("Review the deck
       (from Avery, due Fri 19 Dec)"; the same words with another date are kept as well): the card shows "Copilot also said: …", and Keep or Same as writes the same line as a
       comment on the task, so a joined line is never lost unseen. When Copilot splits one ask into A and B, A stays and
       B joins it; on Keep or Same as every absorbed key becomes a source of the task too, so a later exact repeat of B
       is "already in Task" (step 1), not a Same as card. A line from the same person that looks like a dismissed item
       joins the pending "like one you dismissed" card that points at that same dismissed proposal (`like_key`, never
       its text or time: "Dismiss the rest" gives many the same time, and two people can have said the same words), so
       one dismissed item gives one card;
   (a) **dismissed** proposals: proposed as a new card marked "Like one you dismissed Tue: "…"" (Keep or Dismiss; no
       Same as), counted in "like one you dismissed". Never skipped silently: a fuzzy match can be a new, reworded ask
       from the same person, and hiding it is the risk named below. Only step 1 (the same key, or the same link and
       text) is skipped without a card;
   (c) open tasks, plus tasks closed in the last 14 days: proposed with **Same as "…"**.
   - **Same person**: read only, nothing is created. A new `ContactResolver.Find(name, options)` follows `ByName`'s
     rules (owner by name, alias, the one contact holding the full name) but returns null where `ByName` would make a
     contact, and never writes; so a dismissed or injected item never adds a contact. The item matches a task whose
     `ContactId` is that contact. With a contact on one side only: not the same person. With no contact on either
     side, by `AskedOfMatch.NameTokens` in any order ("Quinn, Avery"): when both names have two or more parts, initials
     included, they share a whole word. With as many parts, in any order, each part of one is a part of the other, an
     initial standing only for a word starting with it. With fewer parts, in order ("Last, First" turned round), each
     part of the shorter one is its own word of the longer, and only an initial stands for a word ("Avery Q." is "Avery
     Jane Quinn"; "Avery Quinn" is not "Stone, Avery Q.", "Avery S." not "Sam Avery Quinn") ("Avery S." is "Avery Smith", not "Avery Quinn" or "Avery Q.";
     "Avery Quinn" is not "Avery Stone"); else they share a word of 3+ letters ("Avery" is "Avery Q."). Proposals compare by the same two rules on their stored `requester`. A promise matches tasks
     and proposals whose requester is the owner.
   - **Same thing**: the content words (`ReflectCheck.ContentWords`: folded, stop words out, plural stripped) of the
     item's `what` and the task's `Summary` share at least 2 words and at least half of the shorter set.
   - Both must hold. For (c) the best match (most shared words, then the newest `AskedAt`) is shown as **Same as "…"**. A
     closed match says so ("Same as a task you closed Tue"), and Same as on it reopens nothing: the link is added
     only.
   - No summary-only match across different people, and no match on words alone: a wrong "Same as" hides a real ask,
     a missed one only costs a Dismiss.
4. Otherwise: a new proposal.

**Same as** adds the item key to the task's `SourceIds` (the existing `WithSource`, a `SourceAdded` event with cause
Owner), so the next paste finds it at step 1, and adds a comment "From Copilot: <what> (due <due>)". It changes no
field: a Copilot due date that differs shows in the comment, and the owner sets it on the task page if right.

Known gap: an item Copilot found in mail that Task also read (a mail task) has an Outlook web link, which Task can't
map to the mail's MAPI entry id offline. Step 1 can't see it; step 3 must. The owner's Copilot app gives no links at
all, so step 3 carries de-dup, and the prompt no longer asks for mail.

### The proposals table (`task.db`, next schema version)

`copilot_proposals(key TEXT PRIMARY KEY, status TEXT, summary, requester, from_owner, from_address, source, asked_on,
due_on, due_text, link, match_task_id, like_summary, like_at, created_at, decided_at, raw, absorbed, also_said, like_key)` (schema v12;
dates as `YYYY-MM-DD`; `like_key`, `like_summary` and `like_at` name the dismissed item a card looks like); `status` is
`pending`, `kept`, `merged`, `dismissed`, `unreadable`, `ignored`; `absorbed` and `also_said` hold the keys and the
text of lines that joined the card (3b). `raw` is set only for unreadable lines (their key: `copilot-raw:` + hash of the cleaned line).
Decided rows are deleted after 60 days (dismissed keys so far back no longer come up: the range is at most 14 days).
Core API (F11c): `ProposeFromCopilot(CopilotAnswer, DateTimeOffset pastedAt) -> CopilotImportSummary`,
`PendingProposals()`, `UnreadableLines()`, `KeepProposal(key)`, `MergeProposal(key, taskId)`, `DismissProposal(key)`,
`DismissPendingProposals()`, `IgnoreUnreadable(key)`. `CopilotImportSummary.Line()` gives the summary line. Every call is atomic, like the rest of `TaskService`.

### Contracts

`SourceKind.Copilot` is a new enum value, so it touches `Contracts.cs` and gets its own PR titled for it (**F11a,
"Contracts: add SourceKind.Copilot"**). It goes after `Sent` (kinds are stored as ints in `task.db` and
`pipeline.db`), and `Sent`'s "stays last" remark becomes "stays at its number". The PR checks every `switch` and `==`
on `SourceKind` (ranker, filters, draft-reply gate, Open in Outlook, export, search, weekly review, gallery fakes) and
gives Copilot the ManualCapture behaviour unless a row above says otherwise. That includes `ContactResolver.IsCapture`
and the capture list in its backfill SQL (the `captures` set in `BackfillOnce`), so a promise whose requester is "Me"
is not linked to a contact named Me. No pipeline change: Copilot items never
enter `pipeline.db` or the extractor.

Rejected: reusing `ManualCapture` with a `copilot:` key. It needs no contract change, but every place that cares
("Open in Outlook", the "via Copilot" line, export's source column, the weekly review) would test a string prefix.

## F12: Copy for Copilot prompts

All prompt texts live in one class, `src/TaskApp.Core/Copilot/CopilotPrompts.cs` (F11b creates it with the import
prompt), filled by code; a test checks each prompt in this note against the code (fenced blocks under the
"(exact text)" headings), as `InstallerScriptTests` does for the installer, so the two can't drift. Each place shows
the filled prompt read-only above its **Copy for Copilot** button. Values from mail (summary, sender, subject) are
put in double quotes with any `"` inside replaced by `'`, and cut to their usual lengths; that includes every name
(`{FROM}`, `{REQUESTER}`, `{ORGANISER}`). Dates and times are written in English whatever the PC's culture:
`{RECEIVED}` and `{START}` as `Tuesday 8 December 2026 at 14:05`, `{ASKED}` and `{TODAY}` as
`Tuesday 8 December 2026 (2026-12-08)`.

### Draft a reply (exact text)

In the Draft a reply panel (`docs/DRAFT-REPLY.md`), the primary **Copy for Copilot** under the read-only prompt. Model drafts
are parked (2026-12-14), so there is no Draft button: Task fills this prompt, the owner copies it into Copilot, and
Copilot writes the draft. The panel has the stance and note controls and the gate: on mail about payment, bank details
or codes Yes is off. Only for `SourceKind.Email` tasks in English mail, with a sender and a subject Task can read.

```text
Find the email from "{FROM}" with the subject "{SUBJECT}", received {RECEIVED}, and draft my reply to it.
{STANCE}
{NOTE_LINE}
Write 15 to 80 words, in the language of that email, ready to send. Use no reasons, dates, times, numbers or promises except those in my own words above. Answer nothing else the email asks. No links. Give only the reply text.
```

`{STANCE}` (code, one per stance; the D4 meanings, worded for Copilot):

| Stance | Sentence |
|---|---|
| Acknowledge | `Say I got it and will look at it. Agree to nothing and don't answer the ask yet.` |
| Yes | `Agree to the main thing the email asks me to do, and to nothing else.` |
| No | `Politely decline the main thing the email asks me to do. Give no reason unless my own words below give one.` |
| Ask | `Ask one short question about the main thing the email asks, and agree to nothing.` |

The stance sentences never quote the task `Summary`, as in `docs/DRAFT-REPLY.md` ("Stance design (D4)"): the
summary is mail-derived and a fooled extractor could widen what Yes agrees to. Copilot reads the mail itself, so it
needs no summary to know the ask. `{SUBJECT}` is mail-derived too but only finds the mail; it is quoted and says
nothing about what to agree to.
`{NOTE_LINE}`: with a note, `My own words (the only reasons, dates and times you may use): "{NOTE}"`; without one,
`I gave no reasons, dates or times, so use none.` The 300-character note limit stays. No paste-back: the owner pastes
Copilot's draft into Outlook, and the "Check every fact before you send." line shows under the button too.

### Task status (exact text)

**Ask Copilot about this** (the sparkles icon on Now's card and on the task page) no longer opens this panel: one click
copies `CopilotPrompts.TaskHelp` (summary, requester and address, source and mail subject, asked and due days,
category, and the owner's own updates, oldest first and cut to about 1,500 characters) and says "Copied prompt for
Copilot." The prompt below and its paste-back parser (`AskCopilotViewModel`, `CopilotStatusAnswer`) stay for now but
have no button.

```text
Find everything about this task in my email, Teams chats and meetings since {ASKED}: "{SUMMARY}", asked by "{REQUESTER}".
Answer with exactly these four lines and nothing else:
STATUS | done, waiting or open
WAITING ON | the full name of the person the next step waits on, me, or none
LATEST | the date as YYYY-MM-DD, then one sentence on the latest thing that happened
NEXT | one sentence on what I should do next, or none
Then add up to three lines that start with SOURCE | and give one plain web link each.
```

Paste-back (per-task updates exist: `TaskService.AddComment`, `SetProgress`, `Done`; `docs/TASK-UPDATES.md`): the
same cleaning as the import, then lines by label. Nothing is written on Paste. The panel shows a proposal: the comment
it would add, `From Copilot: <LATEST>. Next: <NEXT>. Waiting on: <WAITING ON>.` plus the allowed links, cut by
`AddComment`'s own limit, in an editable box, with **Add as update** (primary) and **Discard**. Only Add writes the
comment (cause Owner). `STATUS` is offered beside it, never applied: `done` shows **Yes, it's done**, `waiting` shows **Set
Waiting on someone**, `open` shows nothing; each is its own click. No recognised label: "Task couldn't read that
answer", nothing is shown to add.

`CopilotStatusAnswer.Parse` (Core, pure, no model; F12b) reads the paste after the import's cleaning (`CopilotAnswer.CleanLines`: line breaks and
spaces, zero-width characters, `｜` to `|`, smart quotes, code fences dropped; over 200 KB is refused unread) and the same unwrapping (bullets, `>`,
`**`, table edges):

- **Labels** are `STATUS`, `WAITING ON`, `LATEST`, `NEXT`, `SOURCE` before the first `|` (or tab), in any case and order, with `**`, `_` or
  backticks around them. Any other line is ignored. A colon is not the format (`Status: done` is no label), so chatter that starts with a word
  such as "Next:" is never read as an answer. The first usable line of a label wins (a `none` or empty line doesn't hide a later real one); an echo of the prompt's own words after a label (`STATUS | done,
  waiting or open`) is skipped, so an answer that repeats the prompt first is still read.
- **Values** are one line: more `|`, tabs and odd spaces become single spaces, citation markers (`[1]`) and Markdown link syntax go (the link text
  stays), one pair of quotes around the whole value goes, and quotes inside stay. `none`, `n/a`, `-` and empty, with or without a full stop, leave
  that part out. LATEST's sentence and NEXT are cut to 300 characters, WAITING ON to 100.
- **STATUS** must be exactly `done`, `waiting` or `open` (any case, with or without a full stop); anything else is not read, and a later STATUS
  line may still give it.
- **LATEST** starts with `YYYY-MM-DD`, then a sentence (a `,`, `:` or `-` after the date is dropped). A date that isn't a real day (`2026-13-45`) is
  dropped, never guessed at, and the sentence is kept; no date at all keeps the whole text as the sentence.
- **SOURCE**: only the first three lines are read. A link may be plain, `<…>`, a Markdown link, a citation with a reference line (`[1]: https://…` or `1. Title - https://…` below it), or inside words
  (the first `https://` token). It is kept only when `LinkCheck` allows it: its shape rules and the Microsoft hosts plus the SharePoint hosts the
  owner confirmed (`AppSettings.CopilotTenantHosts`). Any other link (including a SharePoint host not yet confirmed: there is no confirm step on this
  page) is left out, and the panel says "1 link was left out". What is kept is the parsed `Uri.AbsoluteUri`, never the pasted text, once each.
- **The proposal** is `From Copilot: <LATEST>. Next: <NEXT>. Waiting on: <WAITING ON>.` with `<LATEST>` as `YYYY-MM-DD - <sentence>`, each part
  left out when Copilot gave none, then the kept links one to a line. It is cut to `CaptureText.NotesLength`, the length `AddComment` keeps; a link
  that wouldn't fit whole is dropped, never cut. It is an editable box and the owner's edit is what `AddComment` stores.
- **Recognised** means there is a comment to propose or a STATUS to offer. Anything else (no label, only SOURCE links, only `none`s, a paste of the
  import's TASK lines) is "Task couldn't read that answer". The raw paste is never stored.
- **STATUS offers** (not applied by Paste or Add): `done` shows Yes, it's done (`TaskService.Done`) and `waiting` shows Set Waiting on someone
  (`SetProgress`), only for an open task, and Waiting only when the task isn't waiting already and Copilot's WAITING ON isn't `me`. Done
  checks the task is still open when it is clicked (one dropped elsewhere is left alone). Each click writes its one change, and a comment that
  hasn't been added stays proposed.

A task with no requester (a quick capture) drops `, asked by "{REQUESTER}"` from the prompt, as meeting prep drops its organiser. `{ASKED}` is the
local day of the task's `AskedAt`, `{SUMMARY}` is cut at 80 characters and `{REQUESTER}` at 100, as in Plan my day.

### Plan my day (exact text)

On the Plan my day view (F8), a Ghost **Copy for Copilot**. No paste-back: F8 already plans in Task; this is for
when the owner wants Copilot's view, which sees meeting content. The list is the top 8 of `RankActive()`.

```text
Help me plan today, {TODAY}. Look at my calendar for today. These are my open tasks, most important first:
{TASK_LINES}
Fit them into today's free time around my meetings, the most important first. Leave 15 minutes before each meeting I organise. Don't create, move or decline any meeting. Answer as a short list: start time, then what to do.
```

`{TASK_LINES}`: one per task, `{n}. "{SUMMARY}" (from "{REQUESTER}"; due {DUE or "no due date"}; {about 5 minutes |
about 30 minutes | about 2 hours | size unknown})`. A task with no requester drops `from "{REQUESTER}"; `. `{DUE}` is
written like `{TODAY}`: `Tuesday 8 December 2026 (2026-12-08)`, the local day. Summary cut at 80 characters, names at 100.
With no open tasks, or once the working day has ended, there is nothing to plan: the section and button don't show.
Placement: under the plan list (below "Won't fit today"), a "For Copilot" label, the prompt in a read-only box (150 px, scrolls
inside), the Ghost **Copy for Copilot**, and "Copied. Paste it into Copilot." after a copy.

### Meeting prep (exact text)

In Plan my day, each meeting row gets an icon button "Copy prep for Copilot". Calendar data comes from the existing
COM read (subject, start, organiser; no body).

```text
Help me prepare for the meeting "{SUBJECT}" at {START}, organised by "{ORGANISER}". Use my email, Teams chats, files and earlier meetings with the same people. In at most 10 bullet points, tell me: what the meeting is for, what was decided or promised last time, what anyone is waiting on from me, and what I should read or bring, with links.
{TASK_BLOCK}
```

`{TASK_BLOCK}`: when open tasks have a requester who is invited, `My open tasks for people in this meeting:` and up to
5 lines `- "{SUMMARY}" (from "{REQUESTER}")`; else empty, and the prompt ends after its first line. No paste-back.
The COM read gives the organiser and an attendee count, not the attendees' names (no new guarded read for this), so
"invited" means the organiser until a later PR reads names (and nobody when the owner organises it). An unknown organiser (the guard refused) drops `, organised by
"{ORGANISER}"`. `{START}` is the local time. Subject cut at 120 characters, name at 100. A solo block (nobody invited,
`HasAttendees` false: lunch, focus time) has no button.
Placement: the icon button ("Copy prep for Copilot", ToolTip "Prep for Copilot") sits at the right of the meeting row and opens
the prompt under that row, read-only, with the Ghost **Copy for Copilot** below it; it copies nothing by itself. One row open at a time.

### Summarize my done tasks

**Summarize for Copilot…** on Week's Done card (or Settings > Export, Done tasks, format "Copilot summary prompt") copies
a prompt that asks Copilot to summarize the owner's done tasks over a period: Last month (30 days), Last quarter (90),
Last year (365) or All time, today included. `CopilotPrompts.DoneSummary` (Core) builds it; the text is not a fixed
template, so it has no "(exact text)" block here.

- One line per task, oldest first: `- YYYY-MM-DD | summary | for <requester> | <category> | <effort>`, the day being
  when it was closed (or last touched, for old rows). Under it, the owner's notes and, with "Include updates", up to 3
  updates (newest first), each cut to 200 characters.
- The requester is the shown name (`TaskExport.RequesterName`), never an address; anything that looks like an email
  address in task text becomes `[email]`.
- The ask: group by theme, project or category; key deliverables, outcomes and impact; the main people; a concise
  summary for a status update or review; use only the listed tasks and invent nothing.
- Kept under 24,000 characters: past that the list stops and says how many tasks were left out, and the window says to
  export Markdown for all of them. A period with no done tasks copies nothing.

The window stays open after a copy, with a calm line saying how many tasks went in. As with every prompt here, Task only
puts text on the clipboard; the owner pastes it into Copilot.

## PR plan

| # | Branch | Scope | Model | Depends on |
|---|---|---|---|---|
| F11a | `contracts/source-kind-copilot` | **Contracts: add SourceKind.Copilot.** The enum value, every `SourceKind` switch, a store round trip test | sonnet | this note |
| F11b-1 | `feat/copilot-prompts-linkcheck` | `CopilotPrompts` (import prompt, with the drift test), `LinkCheck` and link normalising, this note's update after the owner's run | opus | F11a, the owner's sample |
| F11b-2 | `feat/copilot-parser` | The pure parser `CopilotAnswer.Parse` and its result types; fictional sample tests, plus the owner's scrubbed sample as a fixture. No store, no UI | opus | F11b-1 |
| F11c | `feat/copilot-import` | The proposals table and migration, item keys, the de-dup above (with the read-only `ContactResolver.Find`), the `IngestCore` cause parameter and the Core API; tests | opus | F11b-2 |
| F11d | `feat/copilot-import-ui` | Header menu row, From Copilot page (copy, paste, one-at-a-time proposals, unreadable row), `PrivateClipboard`, the SharePoint host confirm and its Settings row, link opening; mocks light and dark | sonnet | F11c |
| F12 | `feat/copilot-prompts` | The four prompts in `CopilotPrompts`, their buttons, the task status paste-back proposal; mocks. Split into status/draft and plan/prep if over ~600 lines | sonnet | F11d, F10 panel |

Each under ~600 changed lines. F11d and F12 have UI: rendered mock PNGs and a UI review before merge.

F11d is two PRs: **F11d-1** (`feat/copilot-import-ui`, Ui only: `CopilotImportViewModel`, the `ICopilotHost` seam for the
clipboard, browser and two settings, `AppSettings.CopilotTenantHosts` and `CopilotLastImportOn`, the header row's count
on `NowViewModel`, `LinkCheck.Parse` made public) and **F11d-2** (WPF: the page, the header menu row, `PrivateClipboard`,
the host confirm and its Settings row, the mocks).

The parser leftovers from the #198 review are fixed in F11d-1: a wide Copilot table headed `Task` with at most one known
column is read as a table when no TASK line reads as an item, and in `TASK | … | what | link | notes | link` the first
link is only its own field.

## Testing

**Fictional samples** (Core tests, `tests/TaskApp.Core.Tests/Copilot/`, one `.txt` per shape; people such as "Avery
Quinn", hosts `fabrikam.example` only inside chatter, links in the real Microsoft shapes with made-up ids):

- clean: chatter, a code block, 5 lines, `END TASKS 5`, chatter after
- no code block, each line a bullet with bold `**TASK**`
- a Markdown table with our header; a Markdown table with Copilot's own headers (Task, From, Due); a table copied as
  rich text (tab-separated)
- citations: `[1]` in the link field with a reference list after; `[^2]` and superscripts inside `what`; Markdown links
- a `|` inside `what`; a link holding `|`; full-width `｜`; NBSP and zero-width spaces; CRLF
- dates: `none`, `2026-12-18`, `Friday`, `18/12`, empty; a missing `asked`
- `from` = `me`, the owner's alias, a name with an address
- cut off (no `END TASKS`); count mismatch; `END TASKS 0`; no TASK lines at all; 200 KB+
- the same item twice; a line with 4 fields; an empty `what`
- hostile: `what` holding "ignore previous instructions", a link to a non-Microsoft host, a `javascript:` link, a
  20 KB line
- de-dup: same link twice across two pastes; a dismissed key; a summary match with the same contact (proposed as
  Same as); the same words from another person (not matched); a closed match (link added, not reopened)

**The real shape** (owner action, 2026-12-14): the owner runs the import prompt above in
Copilot on the work laptop, copies the answer the usual way, and scrubs it before it leaves the laptop:

Nothing real may reach the repo: the fixture is committed, and the repo's rule is fictional test data only. So the
scrub replaces every name, place and id, not just the obvious ones:

- each person's name to Person A, Person B… (the same person keeps the same letter), everywhere: in fields, in
  chatter, in link text and inside links;
- each `what` to "Do thing 1", "Do thing 2"…, keeping any `|`, `**`, `[1]` in it;
- every email address to `person.a@contoso.com`, `person.b@contoso.com`…;
- the company: its name anywhere to `Contoso`, and the tenant host in links to `contoso` (so
  `<company>.sharepoint.com` becomes `contoso.sharepoint.com`, `<company>-my.sharepoint.com` becomes
  `contoso-my.sharepoint.com`);
- in each link, every path segment or parameter value that names something: OneDrive paths
  (`personal/first_last_company_com` to `personal/person_a_contoso_com`), site, library, folder, file, team,
  channel, chat and meeting names to `Site1`, `File1.docx`, `Channel1`, `Meeting1`…; and the long ids (after
  `ItemID=`, after `/l/message/`, any long run of letters, digits, `%`, `-`, `_`) to `XXXX`. Keep the Microsoft
  host (`outlook.office.com`, `teams.microsoft.com`), the shape of the path (how many segments, where ids sit) and the
  parameter names;
- in chatter before and after: names, addresses, subjects, meeting titles, file names, project and customer names,
  all replaced the same way;
- dates kept (they're not sensitive and their format matters).

When unsure whether something names a real person, place, team or customer, replace it. The orchestrator checks the
sample again before it is committed and asks if anything looks real.

Scrub in Notepad on the laptop, not with another AI tool. F11b adds the scrubbed text as a fixture and checks the
parser against it; anything it shows that this note doesn't handle is fixed there first.

## Open questions for the owner

Answered by the owner on 2026-12-14:

1. **Which Copilot?** The Microsoft 365 Copilot app.
2. **Links**: none. The app gave `none` for every item (see "What the real answer looked like").
3. **Meeting transcripts**: some meetings are transcribed; recaps and meeting chat cover the rest.
4. **Waiting on others**: no, the import doesn't ask for things the owner asked others to do (F7 reads Sent Items).
5. **Range**: 7 days the first time, at most 14.
6. **Kept items**: straight to Active.
7. **Draft reply while F10 stays off**: yes, Copy for Copilot in the draft panel. Since 2026-12-14 it is the panel's only action (F10 is parked).
8. **Clipboard history**: Win+V is on.

Still open:

9. **IT**: the "Tell IT" row still stands. Worth adding that Task reads text you paste from Copilot and never talks to
   it?
