# UI direction

Calm, small, one thing at a time. Reference mock: `mock.html`, opened with `#<screen>-<light|dark>`:

- Now: `now`, `nowreply` (you replied on this thread: the line stands in the nudge line's place, "Show my reply" under the why-line, a Ghost "Not yet" after More), `nowmail` (a mail task: "Open in Outlook" under the explanation), `nowmailerror` (its quiet line), `allmail` and `allmailerror` (All tasks: an icon button on mail rows, one quiet line under the filter),  `nowempty` (nothing active, triage waiting: "Sort 4 new things"), `empty` (first run), `alldone`,
  `snoozed` ("Next up at 14:30."), `undo` ("Done · Undo" for 6 s, and a 3-line title), `loaderror` (Try again), `banner`
  (store didn't open), `quickwins` (none left: usual order), `error`, `focus`, `keepgoing`, `menu` (More actions: snooze, effort
  with a tick on the current one, Set status, "Add update…", "Draft a reply…" on a mail task in English, not for me; the
  mock doesn't draw "Draft a reply…"), `nowmenu` (the header menu: Add a task, Plan my day, This week, End of day, Pause reading mail with its three lengths, Settings), `calendar` (Pick a day), `note` (a
  capture's text behind "Show note"), `noteopen` (open: muted) and `notelong` (more than about 6 lines: it scrolls
  and the scrollbar shows; the box takes Tab, so the keyboard scrolls it and the text can be copied)
- All tasks (behind "All tasks" beside "Then"): `alltasks`, `allreply` (a row with the reply line, "Show my reply" and a Ghost "Not yet" before Details), `allmenu` (the "Everyone" menu: contacts with active
  tasks, their counts where a key would be) and `allcontact` (the chosen contact's chip, its weight chips)
  Search and history (the search box under the title, Ctrl+F or `/` to reach it; "Include done and dropped" in the
  footer): `allsearch` (typed text, the clear button, a snoozed task found with its state), `allsearchempty` ("Nothing
  matches “…”." and a hint to turn on history), `allhistory` (open tasks, then "Done and dropped" newest first, each with its state and day, "Show
  more" after 200). The three screens above were drawn before the box and the footer switch and are not re-rendered yet.
- Task page (All tasks row "Details", Now menu "Add update…"): `detail` (status chips, the comment box with its one Add,
  the timeline newest first: comments in body text with a delete icon, system lines in Caption, mail lines with Open in Outlook),
  `detailempty` ("No updates yet. Add one below."), `detailbackfill` ("History starts Tue 9 Dec" above lines rebuilt from what
  Task kept; an undated follow-up shows no time). `menu` now has "Set status" and "Add update…"; `alltasks` rows have "Details".
  Ask Copilot about this (F12b, only when the app has a clipboard; `docs/COPILOT.md`), drawn scrolled down to Update: the three `detail*` screens above
  now have the Ghost "Ask Copilot about this" beside Add. `askclosed` (panel closed), `ask` (the panel: hint, the filled prompt read-only, "Copy for
  Copilot" and "Paste from Copilot"), `askdone` (after a paste: the proposed update in an editable box with Primary "Add as update" and Ghost "Discard",
  and "Copilot says this task is done." with Secondary "Done"; the page's own Add has turned Secondary), `askwaiting` (the same with a link left out
  and "Set Waiting on someone"), `askunread` ("Task couldn't read that answer.", nothing to add), `askadded` ("Added as an update." under the buttons,
  the update at the top of the timeline, the status offer still there). The panel screens are 820 px high (the panel scrolls with the page in the app).
  Only these five were re-rendered; the other All tasks screens still show rows without "Details".
- Every screen but Now shows the shared "← Back" at its top left (2026-12-14), and none has a bottom "Back to Now" button; triage's paused, done and empty cards have no Back button of their own. Morning triage (four buttons: Keep, Snooze, Not for me, Already done): `triage` (a mail card: subject line and "Open in Outlook"), `triagepreview` (the mail's sender, time and first lines under the subject, read live from Outlook), `triagepreviewoff` (Outlook closed or the mail unavailable: one quiet line "Couldn't show this mail here"), `triagereply` (the reply line under the summary), `triagecapture` (no mail: no subject, no button), `triagemailerror` (the quiet "Couldn't open that mail in Outlook." line), `triagepaused`, `triagedone`, `triageerror`, `triageempty`
- End of day: `eodconfirm`, `eod`, `eodmore`, `eodzero`, `eoderror`
- Plan my day (behind "Plan my day" in the Now header menu; a suggestion that writes nothing): `plan` (meetings muted, suggested tasks
  each with the ranking's reason), `plannocal` (the calendar couldn't be read: one plain line, planned against an empty
  calendar), `planwont` (what doesn't fit under "Won't fit today", with how long each needs), `planmany` (five rows, then "and 4 more"), `planfull` (a day with
  no gap left; a meeting under way), `planover` (the working day has ended: no "suggestion" line, nothing is suggested). The header menu with
  its item is `nowmenu`. Copy for Copilot (F12a, only when the app has a clipboard; `docs/COPILOT.md`): `plancopilot` (under the list, a "For Copilot"
  label and Caption line, the Plan my day prompt in a read-only box, Ghost "Copy for Copilot"; a meeting with other people has the copy icon at the right
  of its row, Team sync here; lunch and focus blocks have none), `plancopied` ("Copied. Paste it into Copilot." under the button), `planprep` (the icon
  opened Budget review: its prep prompt under the row with its own Ghost "Copy for Copilot"; the plan's own section is below it and scrolls, so it is out of
  view) and `planprepcopied`. Only these four were rendered; the other plan screens predate the section and don't show it.
- This week (the header menu's "This week"): `week` (done, slipped with the reason under each, who you owe most), `weekempty`
  ("Nothing ticked off this week.", "Nothing slipped this week.", "Nobody is waiting on you."), `weekmore` (five of each, "and N more"; "Who you
  owe most" is below the fold, so the list scrolls), `weekearlier` ("Last week": no "who you owe", "Later" appears) and `weekerror` (Try again; no Earlier or Later while it shows). "and N more" done tasks is a link that opens All tasks with history on
- From Copilot (F11, the header menu's "From Copilot…", `copilotmenu`: the row reads "From Copilot (3 to look at)" while proposals wait; the
  page is `Copilot/CopilotView`): `copilot` (before a paste: Since, the prompt in a read-only box, "Copy for Copilot" primary, "Paste from Copilot", the
  clipboard-history note), `copilotcopied` ("Copied. Paste it into Copilot…"), `copilotempty` (an error line: no text on the clipboard),
  `copilotsummary` (the summary line, then one card with an "Open in Teams" link), `copilotsame` ("Same as "…"" under Keep and Dismiss),
  `copilotlike` ("Like one you dismissed…" and "Copilot also said: …" notes, "The last one"), `copilotask` (an unconfirmed SharePoint link:
  "Is … your company's SharePoint?" with Yes and No, the link as text, no Open button), `copilotplain` (a link Task won't open: its text only),
  `copilotnotes` (the parser's notes under the summary: a count mismatch, a cut-off answer), `copiloterror` ("Couldn't save that. Try again."),
  `copilotloaderror` ("Can't read the Copilot items." + Try again), `copilotunreadable` and `copilotunreadableopen` ("2 lines Task couldn't read",
  collapsed and open, each with "Add as task" and "Ignore"), `copilotdone` ("All decided."). Settings > Mail & data, "Copilot links": `settingshosts`
  (the confirmed SharePoint sites, each with Remove; the other Mail & data mocks were drawn before this row).
- Meeting-end prompt (a 520 card, bottom-right by the tray): `meeting` (empty), `meetingtyping`, `meetingrec`
  (holding the mic), `meetingtx` (transcribing), `meetingdl` (downloading the speech model, with Cancel),
  `meetingneedsmodel` (first use, before the click that downloads), `meetingerror` (download failed, with Try again).
- Waiting on others (F7, released 2026-12-13): `nowwaiting` (the Now card: "No reply from Sam" line, the ask, "Waiting on Sam", Chase / Still waiting / Done / Drop, no Start), `nowwaitingreply` (the answered line "New reply on this thread today · Done waiting?" with a small Ghost "Not yet" beside it), `allwaiting` (All tasks with the "Waiting on" section under the owed rows: the asks you sent, then your own task marked "Waiting on someone" with Details), `allwaitingundo` (after Drop: "Dropped · Undo", one row left), `settingswaiting` and `settingswaitingaddress` (Settings > Mail & data, the "Track what I ask others" switch on, and off with the need-an-address note). The Settings mocks add the "Sent mail" section only in these two screens (the older Settings mocks don't have it yet). S9b adds `contactwaiting` (the contact page with "Waiting on them" under "Active tasks": the vendor-quote ask with Chase / Still waiting / Done / Drop), `contactwaitingundo` (after Drop: "Dropped · Undo", the section gone with its last row), `allwaitingcontact` (All tasks filtered to Sam Rivers: their owed rows, then "Waiting on"), `allwaitingsearch` (a search for "vendor": one owed row, two waiting rows with the snoozed one marked, and a closed waiting task in the history) and `allwaitingmenu` (the filter menu with "2 · 1 waiting" and a contact only waited on).
- Status lines above the Now card: `status`, `statusguard`, `statusnew`, `statuspaused`, `statuswaiting` (mail
  waiting on battery, with "Read now"; skipped mail, closed), `statusskipped` (the skipped messages listed under the
  buttons: sender in its own column, then the subject; five, then "and N more"; with "Try again"), `statusretrying`
  (skipped mail that can't be read again, with "Clear", above "Trying 3 messages again…"), `statuscut` (Outlook's
  last read was cut short; what it left out is in the tooltip), `statusqueue` (Task's own mail queue failed)
  Reading and pausing mail: `statusreading` ("Reading mail… 3 left", a thin progress bar, Pause), `statusreadingmenu`
  (Pause open: 1 hour, Until tomorrow, Until I resume), `statusmodelwait` ("Waiting for the model · 3 left", only when the model line doesn't already say so),
  `statusmailpaused` ("Mail reading paused until 14:00", what is waiting, Resume), `statusmailpausedhand` (no end time; the paused line has the Lucide pause glyph). "Checking Outlook…" is the
  tray tooltip only (no line: it would make the card jump). The Now "…" menu always carries Pause reading mail (`nowmenu`:
  a heading and the three lengths) or, while paused, "Resume reading mail (paused until 14:00)" (`nowmenupaused`)
- Quick capture (a 520 card): `capture` (from the clipboard), `captureempty` (typing, with the placeholder),
  `captureerror` (a failed save, on its own line), `capturemenu` (Cut / Copy / Paste on a text box)
- Contacts page (480×680, scrolls): `contacts` (the list: "You" first, namesakes told apart by address, a shared
  address, one with none) and `contact` (name, addresses and names with their remove icons, the add boxes, the Shared
  switch, weight chips), `contacttasks` (the same scrolled to its active tasks), `contactshared` (a shared address: no
  alias box, the owner's own name for it, the Shared switch on). The list's "1 possible duplicate" link and a
  contact's "Move some to a new contact…", "This is me…" and "Delete contact…" are in those mocks too.
- Contacts, merge and the rest (480×680): `duplicates` (pairs, each with Review and Not the same), `mergeconfirm`
  (both contacts with their names and addresses, which one is kept, "Keep … instead"), `mergeowner` (the second
  ask when merging into You), `mergeundo` ("Merged … into …. Undo" above the page until the next change),
  `mergeundolong` (long names wrap; Undo stays at the right), `contactother` (scrolled: "This is me…" and "Delete contact…"), `mergeundofail` ("This merge can no longer be undone."), `split` (tick what moves out), `deleteconfirm` (says what
  happens to tasks and notes; focus starts on "Keep contact")
- What Task knows (480×680, scrolls): `memory` (notes under their kinds, "Why" open on an effort fact),
  `memoryempty` (first run), `memorymenu` (a row's menu; an effort fact has no Edit), `memoryreset` (the confirm), `memorynotice` (a result in the
  line held at the bottom)
- Export tasks (Settings button, then a 440-wide choice window sized to its content): `settingsexport` (Settings, Mail & data tab,
  with its "Export tasks…" button), `export` (which tasks, which format), `exporterror` (a failed save: one plain line)
- Inbox subfolders (Settings, Mail & data tab, first section: a switch, a quiet status note, and the skip list as a checklist of folder paths):
  `settingsfolders` (on, folders listed, one skipped), `settingsfolderscut` (a status note under the switch), `settingsfoldersclosed`
  (Outlook closed: only the saved skip list and one hint) and `settingsfoldersoff` (switch off: the list is hidden)
- Read older mail (Settings, Mail & data tab, above Export; a days drop-down (1, 2, 3, 7, 14), "Read now", one quiet line under it): `settingsolder`
  (idle), `settingsolderrun` ("Reading mail from the last 14 days… 12 found so far", Read now off, Stop), `settingsolderdone`
  ("Done: 12 new mails queued."), `settingsolderoff` (no mail sync: "Task can't reach Outlook mail. See the status line on Now.") and
  `settingsoldermodel` (the model isn't installed: a note that mail is queued and read once it is). The read belongs to the app, so it goes on
  when Settings closes: `statusolder` is its line on Now ("Reading mail from the last 14 days… 12 found so far.", Stop) and `statusolderend` is how it ended when
  that was a problem (Dismiss; a success says "Done: N new mails queued." with no button and clears itself after 30 s)
- Model download (Settings, Mail & data tab scrolled to the AI model section; the button is the status line's own download): `settingsmodelmissing`
  ("Not installed" + "Download (2.5 GB)"), `settingsmodelrun` ("Downloading the model · 44%", progress bar, Pause), `settingsmodelfail` (quiet error
  line, Resume download back; the Mail & data tab shows the problem dot when you are on another tab). Installed is `settingsdata` / `settingsmore`.
- Start-up (Settings › General, after End of day; "Start Task in the tray when I sign in" is on in every Settings screen): `settingssigninother` (the Run value starts another Task.exe: switch off, muted "Starts a different copy of Task: <path>"), `settingssigninerror` (Windows refused the change: switch back off, one quiet line)
- Settings (480×680, four tabs: General, Shortcuts, You, Mail & data; a tab scrolls if its page is longer): `settings` (General: rituals and meetings),
  `settingsshortcuts` (one field recording), `settingskeys` (a tab with keyboard focus), `settingsyou` (you, Contacts…, What Task knows),
  `settingsdata` (read older mail, export, model, data); `settingserror` (a bad time on General, and the red dot on the Shortcuts tab it
  is not on), `settingserrorkeys` (the shortcut another app owns, dot on General), `settingssave` (the save-error line above the tabs, a
  shortcut turned off), `settingsmore` (Mail & data scrolled to the end: model path, Open folder, Data and the privacy line)
- Other: `traymenu` (the tray menu, opened from
  the keyboard; Check mail now and the three pause lengths), `traymenupaused` (Resume reading mail instead; the icon
  wears two bars), `trayicons` (the tray icon plain, reading and paused, at real size and 4x, with its tooltip),
  `stillclosing` (the quiet balloon when Task is started again while the old copy is still
  closing, after about 25 s)

Each is rendered at real size (440×600 including the title bar, unless noted) to `<screen>-<theme>.png` here. These
are mock renders, not WPF captures; the WPF app matches them. Re-render all of them after changing the mock:

```
docs/ui/render.sh        # headless Chrome, 1x; CHROME=/path/to/chrome to override
docs/ui/render.sh allsearch allhistory   # only the screens named
```

Wide mode (approved 2026-12-14, being built) has its own mock, `wide.html`, rendered to `wide-*.png` by `render-wide.sh`; see `WIDE-MODE.md`.

The rules (type scale, spacing, icons, controls, window frame, contrast) are in `DESIGN.md`.

- **Type:** Inter, bundled with the app (and loaded by the mock from the same files).
- **Color:** warm paper neutrals, one moss accent for the single primary action, amber only for a nudge
  ("Sam asked again today"). Dark mode is its own palette, not an inversion. High contrast uses system colors only.
- **Tokens:** `src/TaskApp.App/Theme/Tokens.xaml` is the only place colors and spacing live (type sizes: `ThemeManager`);
  `ThemeManager` follows Windows light/dark, high contrast and text size.
- **Words:** "Try again" (never Retry); every screen's way out is the "← Back" at its top left (Esc too); the three capture boxes (quick capture,
  screen capture, meeting) share one placeholder ("Type the task…") and one row: "Add task", a ghost dismiss, then
  the keys as keycaps (they wrap at larger text sizes).
- **Rules:** one primary button per screen; no lists on the main surface beyond "Then" (two rows); every action has
  a plain-letter key.
- **Errors:** an action's error is one short line above the card in the error color ("Couldn't save that. Try again.");
  it stays until the next action and screen readers announce it. A failed load replaces the card ("Can't read your
  tasks." + Try again). If the task list can't open, a banner says "Nothing will be saved this session." all session.
