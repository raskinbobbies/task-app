# Design rules

Task is a calm panel, small by default, for people who work best with one thing in front of them. Every rule here serves that:
one focal point per screen, nothing that moves unless you moved it, and no stock Windows look anywhere.
The mock (`mock.html`, rendered to the PNGs here) is the picture; the code is in `src/TaskApp.App`:

| What | Where |
|---|---|
| Colour, spacing, radius tokens and text styles | `Theme/Tokens.xaml` |
| Type scale, font, sizes scaled by Windows text size, shadows per theme | `Styles/Typography.xaml`, `Theme/ThemeManager.cs` |
| Every control template and the window frame | `Styles/Controls.xaml`, `Controls/WindowFrame.cs` |
| Icons | `Assets/Icons/Icons.xaml`, drawn by `Controls/Icon.cs` |
| Font files, app and tray icons | `Assets/Fonts`, `Assets/Icons` |

## Type

**Changed: 2026-12-15 (Focus visual alignment).** Switched from bundled Inter to **Segoe UI Variable Text** (with `Segoe UI` fallback), matching Focus and eliminating light-mode ClearType subpixel fringing. Implicit styles apply `Face.Text` (`Segoe UI Variable Text, Segoe UI`) to every TextBlock, TextBox, button, menu, tooltip and the day picker. `ThemeManager.TypeScale` and Windows text-size scaling are unchanged.

| Role | Size / line | Weight | Used for | Resource |
|---|---|---|---|---|
| Display | 22 / 28 | 600 | The Now task, ritual headings ("Three done today.") | `Text.Title`, `Text.Heading`, `Text.Display` |
| Title | 17 / 24 | 600 | Dialog headings ("What needs doing?") | `Text.Subtitle` |
| Body | 14 / 20 | 400 | Everything else; menu items | `Text.Body`, `Text.Muted` |
| Label | 13 / 18 | 500 | Section labels, **button text**, chips | `Text.Label` |
| Caption | 12 / 16 | 400 | Hints, metadata, the title bar name (Regular, in Muted) | `Text.Hint`, `Text.Caption`, `Text.Section` |
| Numeral | 44 / 48 | 300 | The focus timer, tabular figures | `Text.Numeral` |

Sizes are `Font.<key>` and line heights `Line.<key>` (DynamicResource), scaled by Settings › Accessibility › Text size.
Button text is the Label role because Inter at 14 is too wide for four actions in a 440 px panel.
Numbers that change in place (timer, counts, calendar days) use tabular figures. No letter-spacing (WPF has none).

## Space, radius, elevation

- **Spacing:** 4-pt steps (`Space.1`–`Space.6` = 4–24). Window padding 24 at the sides and 20 at the bottom; the
  40 px title bar gives the top. Cards pad 20. Related things sit 4–8 apart, groups 20–24 apart.
- **Radius:** window 8 (Windows 11 rounds it), card and day picker 12, control 8 (buttons, inputs), small 6 (chips,
  menu items, tooltips, the nudge, icon buttons). The focus ring is the control radius + 4.
- **Elevation:** two levels, both drawn on a **sibling border** behind the surface, never as an effect on the surface
  itself (that would render its text through the effect). `Shadow.Card` (cards) and `Shadow.Popup` (menus, tooltips,
  the day picker, quick capture) come from ThemeManager per theme: soft in light (8 % / 16 %), deeper in dark
  (45 % / 55 %) so cards still lift off the dark background; none in high contrast, where borders do the work.

### Wide

- The main window is wide from **900 px × the Windows text size**, by width only. Below that the column is 392 px and every
  screen looks as in the 440 px window. The switch is instant; while the window is dragged by its title bar it waits for
  the drag to end.
- Above it: Now (with the focus timer and empty states), End of day and From Copilot use a **560** column; a task page
  opened from Now uses **680**. Now, triage and From Copilot start 8 % of the height down; Now's footer, triage's hint and
  Undo, and From Copilot's "Dismiss the rest" follow the card.
- Triage is **1000** together, centred: the card on the left, **500** (wider, up to 62 % of the pair, when its four buttons
  need it in one line at a large Text size) and, 40 px on, the mail on a quiet sheet down to the window's bottom.
- All tasks fills the window: the list is **32 %** of the width, **340 to 440**, in the window's own padding; the task stands on a
  Card sheet that reaches the window's right and bottom edge (radius 12 at its top left, a Line edge), its text at most
  **680** and centred.
- Back stays at the window's top left when the column under it is centred.

## Colour

**Changed: 2026-12-15 (Focus visual alignment).** Aligned to Focus's cool Fluent neutrals and cobalt accent (`#2563EB` light / `#6EA0FF` dark), keeping WCAG 1.4.11 ≥ 3:1 `Stroke`, High Contrast system-colour mapping, and amber `Nudge` for "Asked again". `ControlFill` (`#0A000000` light / `#0FFFFFFF` dark; transparent in high contrast) gives Secondary buttons and choice chips a subtle resting fill. Dark mode is its own palette, not an inversion. High contrast uses system colours only (ThemeManager maps every token).

| Token | Light | Dark | Use | Contrast (light / dark) |
|---|---|---|---|---|
| Bg / Card | #F3F3F3 / #FFFFFF | #202020 / #272727 | Window background / elevated card | — |
| Ink | #1B1B1B | #FFFFFF | Text | 17.2 / 14.9 on Card |
| Muted | #5F6368 | #A8ADB4 | Secondary text | 6.1 / 6.6 on Card |
| Faint | #686D73 | #8E939A | Hints, section labels | 4.7 / 5.3 on Bg |
| Stroke | #868A90 | #6E7278 | Control boundaries (buttons, inputs, chips, switches) | 3.1 / 3.1 on Bg and Card (≥ 3:1) |
| Line | #E0E0E0 | #383838 | Dividers and card edges (decorative) | — |
| ControlFill | #0A000000 | #0FFFFFFF | Resting fill for Secondary buttons and chips | — |
| Accent / AccentInk | #2563EB / #FFFFFF | #6EA0FF / #141923 | Primary action, selection, focus | 5.2 / 6.8 |
| Accent on AccentSoft | #2563EB / #EBF2FF | #6EA0FF / #1E2D45 | Selected chip | 4.6 / 5.4 |
| Nudge on NudgeSoft | #8A5A12 / #FEF5E4 | #F2C166 / #33291A | The one nudge / "Asked again" | 5.5 / 8.6 |
| Error | #C42B1C | #FF99A4 | The error line | 5.1 / 8.0 on Bg |
| CaptionClose / Ink | #C42B1C / #FFFFFF | #C42B1C / #FFFFFF | Close-button hover (Windows 11 red) | 5.7 / 5.7 |

**Stroke vs Line (decided 2026-12-10).** `Stroke` (≥ 3:1 against Bg and Card, WCAG 1.4.11) marks the boundary of
every interactive control: the text box, Secondary and Small buttons, the switch track (every CheckBox and toggle),
choice chips, and today's ring in the day picker. `Line` is decorative only: card edges, popup edges, row dividers,
the progress track. Line stays light on purpose: dividers are decoration and a 3:1 line on every row would be loud.
So anything you can click has a Stroke edge or a fill, and nothing that only groups or separates uses Stroke.
Hover may darken a Stroke edge (to Faint or Muted), never lighten it below 3:1.

## Icons

**Lucide** only (ISC, `Assets/Icons/LICENSE-lucide.txt`), converted to 24-unit geometry by `lucide2xaml.py` and drawn
by `ui:Icon` at **16 or 20 px**, stroke 1.75 px at 20 and 1.5 px at 16 (constant in pixels), round caps and joins,
colour from the text around it. The geometries are frozen (`po:Freeze`). In a button: `ui:ButtonIcon.Data="{StaticResource Icon.Play}"`, 16 px, 6 px before the
text.

| Icon | Meaning | Where |
|---|---|---|
| `Icon.Play` | Start / keep going | Launch in Focus, Keep going |
| `Icon.Check` | Done / keep | Done while focusing, Keep in triage, done rows at end of day |
| `Icon.Clock` | Snooze | Snooze where it is the row's primary action |
| `Icon.More` | More actions (menu) | Icon-only menu buttons: the Now header menu (Add a task, End of day, Settings) |
| `Icon.Scan` | Screen capture | Capture-from-screen entry points |
| `Icon.Inbox` | Triage | The "4 to triage" link |
| `Icon.Calendar` | Pick a day | Date entry points |
| `Icon.ExternalLink` | Show this in another app | "Open in Outlook": triage card, Now card, All tasks rows (icon-only there) |
| `Icon.Trash` | Delete | The delete icon on a comment in the task page's timeline (named "Delete the comment …") |
| `Icon.FolderOpen` | Open a folder | Settings: model and data folders |
| `Icon.ArrowLeft` | Go back | The shared "← Back" (`Button.Back`) at the top left of every screen but Now |
| `Icon.ChevronLeft/Right/Down` | Move / open | Day picker arrows, menu buttons |
| `Icon.Maximise`, `Icon.Restore` | Window | The main window's title bar only |
| `Icon.Minimise`, `Icon.Close` | Window; clear | Title bar; `Icon.Close` also on the contact filter's chip (the minimise line sits 0.75 units low so it lands on a half pixel at 16 px) |
| `Mark.Glyph` | The app | Title bar mark; **filled**, not stroked: `<ui:Icon Data="{StaticResource Mark.Glyph}" IsFilled="True"/>` |

Rules: an icon only where it adds meaning, never decorative. **At most one icon per row of actions, on its primary
action** (one focal point; it also keeps rows narrow). Icon-only buttons always have `AutomationProperties.Name` and a
tooltip. No Unicode glyphs or emoji standing in for icons (✓ ‹ › ✕).

## Controls

All templates are in `Styles/Controls.xaml`; nothing shows a stock WPF/Win32 look.

- **Back (`Button.Back`, one style, 2026-12-14):** every screen except Now has the same "← Back" at the top left of its
  content: Ghost.Small with `Icon.ArrowLeft`, its label "Back" (AutomationProperties.Name too), first child of the
  screen's DockPanel (Dock Top, -8 left margin so the arrow lines up with the content edge, 4 px under it). It sits
  inside the 24 px window padding below the 40 px title bar, so it never touches the drag area. AutomationId
  `<Screen>.Back` (`Triage`, `EndOfDay`, `AllTasks`, `Week`, `Plan`, `Detail`, `Copilot`). Esc does the same, after the
  screen's own Esc jobs (clear the search, empty the update box, close a menu, the Since list). There is no bottom
  "Back to Now" any more: where it was the Primary (Plan, Week, End of day, Triage when paused or done) Enter still goes
  back through the Back button (`IsDefault`). Triage shows it on every card too; B works when paused, done or empty.
- **Triage buttons (2026-12-14):** Keep (Primary), Snooze (with "till tomorrow"), Not for me and **Already done** (key D) in
  one row of four equal Big buttons (6 px apart, no side padding: 83 px each at 440). "Already done" is on every card and
  does what Done does elsewhere (`TriageDecision.Done`, Undo brings it back); it is two lines like Snooze, because one line
  fills the button edge to edge. It replaced the Link "Already handled? Done" under the reply line, which now shows only the
  Hint. The bottom hint names the keys on a card ("K keep · S snooze · D done · N not for me · Esc stop", trimmed with an ellipsis if it ever runs long) and says "Esc to stop" while paused. Paused focuses "Keep going", so a stray Enter or Space doesn't leave the sitting.
- **All tasks, "Waiting on" (2026-12-14):** the section holds both kinds: first the asks you sent (F7, Chase / Still waiting /
  Done / Drop, by when they come back), then your own tasks marked "Waiting on someone" on the task page, as ordinary
  rows (Details) in the order they had in the main list; they leave the main list. The row's why-line says "Waiting on
  someone". A new mail that ends the wait puts the task back in the main list on the next refresh. The section shows with
  "Track what I ask others" off too. Mock: `allwaiting`.
- **Buttons:** Primary (moss fill, one per screen), Secondary (Stroke outline), Ghost (text only, the least likely
  action; at the end of a row its text aligns with the card edge), Small and Ghost.Small (radius 6, 3 × 8 padding:
  "Tomorrow" in a row, "Skip triage today" in a footer), Link (header counts), Icon (32 px square), Caption (title
  bar). Primary, Secondary and Ghost are at least 36 px tall. Every button: hover lays a 7 % wash of its own text
  colour, pressed 14 %, disabled 40 % opacity.
- **Draft a reply panel (Now card):** while it is open, its "Copy for Copilot" is the one Primary and "Launch in Focus" turns
  Secondary (no icon, never the default button). Opening it focuses the note and scrolls Copy into view; a focus lost
  while it is open goes to Copy. A trimmed heading shows in full in a tooltip.
- **Reply line (offer Done when I reply):** where a nudge line would stand (never both): Pill, Caption, Nudge text
  (`NowView`, `Now.ReplyLine`): "You replied to Sam today · 10:42", or "You replied on this thread today · 10:42" when the
  recipients weren't read. No toast, no sound, no rank change. A Link "Show my reply" under the why-line, and a Ghost
  "Not yet" at the end of the actions (Start stays the one Primary); Done is the card's own. All tasks rows show the line in
  Hint, a Link "Show my reply" under it and a Ghost.Small "Not yet" before Details; triage shows it in Hint under the summary (the buttons below are unchanged).
- **Mail preview (triage card):** under the "Mail: subject" line, before "Open in Outlook" (`TriageView`, shown when
  `TriageViewModel.HasPreview`): the sender and time in Hint ("Jordan Lee · Today 07:42"), then the first lines of the new
  text (about 6 lines, 400 characters, quoted history and signature cut) in a read-only TextBox drawn as text (Brush.Muted, 13 px,
  116 high, scrolls past it, selectable; the same pattern as the Now note). Read live from Outlook when the card shows
  and held in memory for that card only. When Outlook can't give it (closed, mail moved, busy, slow) one Hint line "Couldn't
  show this mail here" stands in its place: no error text, no dialog, the rest of the card unchanged. A card with a mail keeps
  that room (the Hint line and 116) from the moment it shows, so the buttons never move when Outlook answers or doesn't; a
  card with no mail has none. In a window too short for the card (large text, a small height), only what is above the buttons
  scrolls (arrows and Page keys once it has focus, or the wheel) and the buttons stay in view; where it all fits, nothing
  scrolls and the buttons follow the content.
- **Triage, wide:** the same mail elements stand beside the card (**Wide**, under Space) on a quiet sheet (Card background,
  Line edge, radius 12, card padding, no shadow) whose top is level with the card's and which reaches the window's bottom:
  the subject in Title size at Medium weight without "Mail: " (a step below the task's title, so the card reads first; a
  screen reader still hears "Mail: "), sender and time, up to 15 lines and 1,200 characters of the text (no 116 px limit;
  it scrolls in the sheet), then "Open in Outlook" right under the text. Each button is as wide as its words in one line
  ("Snooze till tomorrow", "Already done"), two and two when even a wider card can't hold them. Nothing on the mail side
  moves the card's buttons. A task with no mail shows one Hint line there, "No mail with this one."; with Outlook closed
  the quiet line stands where the text would. Paused, finished and empty show nothing there. Tab: the card's buttons, Undo,
  the mail, Open in Outlook. A screen reader knows the side as "The mail". Crossing the breakpoint moves the elements, so
  focus stays and Outlook isn't read again (the narrow card shows the first 6 lines and 400 characters of the same text).
- **Waiting on others (F7, released 2026-12-13, on by default; needs an address in Settings > You):** the Now card for a task
  the owner asked someone for (`NowView`, shown when `NowViewModel.IsWaiting`). The nudge Pill reads "No reply from Sam · asked 7
  days ago", the title is the ask, the why-line is "Waiting on Sam · asked 7 days ago · due Friday". Actions: Primary "Chase"
  with the external-link icon (C; opens the sent mail, `Now.Chase`), Secondary "Still waiting" (W), "Done" (D), "Drop" (N). No
  Start, More, snooze, effort or status. With an answer the Pill reads "New reply on this thread today · Done waiting?" and a
  Ghost.Small "Not yet" sits beside the answered line (with the four buttons below it wrapped onto a line of its own at 440 px). All tasks gets a "Waiting on" Section under the
  owed rows: Body summary, Hint lines, and Ghost.Small Chase, Still waiting, Done, Drop (and Not yet with the answer line)
  wrapped under the text; after Done, Drop or Still waiting a Muted "Dropped · Undo" line stands under the filter (the section
  goes with its last row, so the line is outside it). Settings > Mail & data, under "Sent mail": the Switch "Track what I ask
  others" with a Muted note ("Reads your sent mail on this device ... takes effect the next time Task starts", or "Add your mail
  address on the You tab first ..." while there is none). Mocks: `nowwaiting`, `nowwaitingreply`, `allwaiting`,
  `allwaitingundo`, `settingswaiting`, `settingswaitingaddress`. No new colours or styles. While the switch shows, the header
  menu has "All tasks": the list is otherwise reached only through "Then", which a lone waiting task doesn't have.
  **S9b:** the contact filter and the search narrow the "Waiting on" section as they do the owed rows (a search also finds
  snoozed ones, the state in the Hint line); the filter menu lists someone only waited on and gives each count as "2 · 1 waiting"
  or "1 waiting" in the key column; the history lists closed waiting tasks as "Waiting on Priya Nair · Done · Tue 9 Dec". The
  contact page (480 px) gets "Waiting on them" (the Contacts.Heading) under "Active tasks", with the same rows and Ghost.Small
  buttons as All tasks; its "Dropped · Undo" Muted line stands under the section, outside it. Mocks: `contactwaiting`,
  `contactwaitingundo`, `allwaitingcontact`, `allwaitingsearch`, `allwaitingmenu`. No new colours or styles.
- **From Copilot page (`Copilot/CopilotView`, F11):** a page like the task page: label "From Copilot" with "1 of 3" in Caption at the right, the shared "← Back" at the top left, "Dismiss the rest" Link at the bottom right while proposals wait. Before a paste: one Muted sentence, a "Since" combo box, the prompt in a read-only
  text box (Muted, 150 px high, scrolls inside), "Copy for Copilot" (Primary, the page's one) and "Paste from Copilot" (Secondary), then the clipboard note in
  Caption. After a paste: the summary line (Heading), the parser's notes in Caption, then one card like morning triage: summary (Title), who and when (Muted),
  optional Caption notes, the link, and Keep (Primary) beside Dismiss with "Same as "…"" under them when a match was found. Links: Open (Link with the external-link
  icon, and "opens teams.microsoft.com" in Caption) only when allowed; an unconfirmed SharePoint host shows the question with Yes and No and the link as text; any
  other link shows as text with no button. Lines Task couldn't read sit after the last proposal behind one Link toggle ("2 lines Task couldn't read"), each raw
  line in Muted with "Add as task" and "Ignore". Errors are one line above the card in the error colour; "Try again" shows only for a failed load. Enter never
  decides a card: Keep is a button to press. Esc goes back to Now; Ctrl+V pastes while the prompt shows.
- **Plan my day, for Copilot (`Plan/PlanView`, F12a):** under the plan list (24 px gap) a Label "For Copilot", a Caption line, the prompt in a read-only text box
  (150 px high, scrolls inside, as on the From Copilot page), a Ghost "Copy for Copilot" at its left edge and a Caption "Copied. Paste it into Copilot." after a copy
  (a failed copy says "Couldn't copy. Select the prompt and press Ctrl+C."). The section is part of the page's scroll; the shared Back at the top left stays the way out. A meeting
  row with other people gets a 28 px Icon button (Lucide copy, ToolTip "Prep for Copilot") at its right; it only opens a box under the row (the same read-only text box and
  Ghost button, one open at a time, no extra border). Task never copies on its own: the text goes to the clipboard only on the Copy button, through `PrivateClipboard`
  (out of Win+V history and cloud sync). New icon: `Icon.Copy`. Mocks: `plancopilot`, `plancopied`, `planprep`, `planprepcopied`.
- **Plan my day, wide:** **1032** together, centred, under the heading: the day and "Won't fit today" on the left, "For Copilot" on the right
  (1.15 to 1, 56 px apart), level with the day's first row. The left side scrolls by itself (a tab stop only then). The prompt box loses its 150 px cap:
  it is as tall as its text until the window's room runs out, then scrolls inside, so Copy stays in view. A screen reader hears the sides as "Your day"
  and "For Copilot". Tab takes the left side, then the prompt and Copy. The same elements in both layouts, so crossing keeps focus and an open prep box.
- **Switch:** every CheckBox and the "Quick wins first" switch; Stroke track edge and knob, Muted on hover. **Chips:** every
  RadioButton; Stroke edge.
- **Text box:** Card fill, Stroke edge, a 2 px Focus ring over the edge while typing (the text doesn't move), moss
  selection at 30 %. The quick-capture box drops the edge and the ring: the card is the input. Right-click gives the
  app's own Cut / Copy / Paste menu (`Menu.Text`), never the stock one. Padding 10,8 is the whole inset (a single-line
  box is 36 px). A placeholder is `ui:Placeholder.Text` on the box: the template draws it in the box's own font, Faint,
  starting on the caret; never a TextBlock laid over the box (`TextBoxPlaceholderTests`).
- **Tabs (Settings):** a segmented strip across the top of the panel (a left rail would eat a 480 px window): a Stroke-edged
  card, 3 px inside, one segment per tab in the Label role; the selected segment is filled like a chosen chip (AccentSoft,
  Accent text; Accent fill in high contrast), hover lays the 7 % wash. A TabControl under our own templates, so
  Ctrl+Tab, Ctrl+Shift+Tab, Left/Right (wrapping), Home and End move between tabs and UI Automation reports each tab and
  the selected one. A tab with an error in it, while you are on another, shows a 6 px Error dot before its name (and "Has a
  problem" as its help text). Messages about the whole window (the save error) sit above the strip.
- **Tabs (All tasks):** "Tasks", "Waiting on (N)" and "Asked again (N)" as the same segmented strip (a TabControl with no pages, styles in
  `AllTasksView.xaml`), between Back's row and the search, in both layouts. Ctrl+Tab and Ctrl+Shift+Tab cycle all three from the list side.
- **"Asked again" badge (2026-12-15):** amber stays the nudge colour (`Nudge` on `NudgeSoft`, outlined in `Nudge` / system `WindowText` in high contrast so colour is never alone). Open chased tasks (`ChasedSinceTouched`) show a compact amber `Pill.Badge` ("Asked again", Narrator: "Asked again by Sam, today") on All tasks rows (narrow and wide), the triage card, and the Now card — where it replaces the amber fill of the nudge line with quiet `Text.Hint` who/when detail beside it, keeping button rows unchanged.
- **Chips (Settings > You: other names, mail addresses):** a list typed into one box, the chips above it. A chip is a
  small Stroke-edged card with its text (click to move it back into the box to change it) and an x ("Remove <text>");
  one that can't be used has an Error edge and Error text, and the reason sits under the box in `Settings.Error`. A
  comma, semicolon, Enter or leaving the box makes a chip; Backspace in the empty box takes the last one back; the first
  Esc puts back what was taken or clears the box, the second closes. Typing a chip or removing one is announced
  ("Added x", "Removed x").
- **Now card swapped by itself** (a sync, a snooze waking) while one of its buttons has focus: focus moves to the header's
  menu button, so Enter can't act on a task the owner hasn't seen. Coming back to the window goes to the main action.
- **Task page (`Now/TaskDetailView`):** the status is three chips ("No status" clears it; pressing the ticked one does nothing), then one
  comment box with the page's one Primary button, "Add" (Ctrl+Enter from the box). The timeline is newest first: comments
  in Body with a Caption time under them and a delete icon; system lines in Caption, Faint, with their time after them
  ("Follow-up mail · Tue 10:02") and, for mail, an icon-only "Open in Outlook". "History starts Mon 8 Dec" marks where
  live history begins above lines rebuilt from what Task kept. Deleting a comment shows "Comment deleted · Undo" docked under
  the page (announced; focus goes to Undo); Undo puts it back with its text, time and place. Like Done's Undo it has no timer:
  another delete, an added update, Back or another task ends it. The two lines don't clear each other. Esc empties a draft, then goes back. The page scrolls;
  Back stays at the top left. A closed task has no status chips (comments still work).
  **Ask Copilot about this (F12b)** sits beside Add as a Ghost button (only when the app has a clipboard) and opens a panel between Add and the
  timeline: a Section label "Ask Copilot", a Caption line, the prompt in a read-only text box (150 px high, scrolls inside, as on the From Copilot
  page), then "Copy for Copilot" and "Paste from Copilot" (both Secondary) and a Caption notice ("Copied. Paste it into Copilot, then copy its whole
  answer."). A paste opens the proposal under them: a Label "From Copilot", the proposed update in an editable box (as tall as the comment box, up to
  160 px), a Caption line when links were left out, **Add as update** (Primary) and **Discard** (Ghost). While a proposal shows, the page's own Add
  turns Secondary so the proposal's button is the one Primary. The status Copilot named is offered below it as Muted text and a Secondary button:
  "Done" (done) or "Set Waiting on someone" (waiting); open offers nothing. Each button is its own click and writes only what it names. With no
  readable label the area holds one Muted line, "Task couldn't read that answer.", and a Caption hint. Ctrl+Enter in the proposal adds that update;
  Esc empties a comment draft, then closes the panel, then goes back. Mocks: `askclosed`, `ask`, `askdone`, `askwaiting`, `askunread`, `askadded`.
- **All tasks, wide (docs/ui/WIDE-MODE.md):** one list of every section with one selected row, and that row's task page beside it.
  The selected row is AccentSoft with Accent text, its fill 12 past the text at both sides; Highlight with Highlight text in high
  contrast; a 2 px Focus ring inside the fill while it has focus. A row holds only its text; its actions are on the task (the
  sheet has no Back): Done and "Open in Outlook" (Ghost) in one line and, above them, the reply line in Muted with "Show my reply" (Link) and
  "Not yet" (Ghost.Small). **An ask you sent** reads "Waiting on Sam Rivers · asked 7 days ago · due Friday" under its title, has no status
  chips, and its line is Chase (the one Primary, with the external-link icon; Add turns Secondary), Still waiting, Done and Drop. While a
  Copilot proposal shows, Chase is Secondary too. Your own waiting task has the ordinary page. After Chase, Still waiting, Show my reply
  and Not yet the same task stays and focus goes to the update box. A second click of a double-click does nothing, nor does a click while
  another task is on its way. Up, Down, Page
  Up, Page Down, Home, End and a click select; the task follows after 150 ms, or at once when focus goes to it. It opens with the top
  row selected. Done or Drop selects the next row and puts "Done · Undo" above the list; Undo brings the row back, selected. A
  task that something else closes while the owner is on it stays at the right with no row selected, so nothing typed lands on
  another task. The sides are named "Tasks" and "Task"; a row tells its place in the list. Below the breakpoint none of this shows.
  **Keys, wide:** Tab goes Back, search, contact, the selected row (the first one when none is selected), the switch,
  then down the task. F6 and Shift+F6 jump between the list and the update box, and change neither. Enter on a row goes to that task's
  update box, also when it is still loading (what is typed until then is dropped; E and `/` open nothing); held or pressed twice it does
  nothing there. Enter on one of the task's buttons likewise acts once. Ctrl+F, `/` and E work from the task too
  (in a text box `/` and E are text). Esc on the task empties the update, then closes the Copilot panel, then goes to the list, where
  "Comment deleted · Undo" stays until another task is selected. Esc in the list clears the search if focus is there, then goes back.
  One press, also a held one, takes one step.
  **Crossing the breakpoint** keeps the list at the same top row; opened fresh, the list starts at the top. Narrowed with focus on a row, the list shows that row with focus on
  its Details. Narrowed from the task, or with an unfinished update, it is the task page, whose Back goes to the list. Widened from a
  task page, focus stays; widened from the list, the row with focus is selected.
- **Week, wide (docs/ui/WIDE-MODE.md):** **1240** at most, centred. Done tasks in a column per day, oldest at the left, under "Tue 9"
  in Label over a Line ("Today" in Ink SemiBold); the tasks as in the narrow list, wrapping. Every workday has a column, a day off
  only with something done. A column shows 5, then the Link "and 2 more", which shows the rest in place and turns into "Show
  fewer". Under them Slipped beside Who you owe most, 40 apart, the reason and the count at each row's right. Earlier and Later
  stand at the right of the title's line, the dates after the title. Tab: Back, Earlier, Later, the days left to right, the
  owed names. A screen reader knows a column as "Tuesday 9 December, 7 done". Crossing the breakpoint keeps focus; from the
  done tasks' button it goes to the first "and N more" (or the page), and back.
- **Combo box (Settings > General: end-of-day time):** the text-box look (Card fill, Stroke edge, 2 px Focus ring) with a
  Muted chevron; the list is a popup card like a menu (`Pad.Popup`, a scroll bar past 260 px), the chosen item in
  AccentSoft and Accent, the pointer or key focus a 7 % wash. Not editable: it offers fixed choices, so there is nothing to
  type wrong. The whole field opens it; Alt+Down, Space and the arrow keys work as in any combo box.
- **Day chips (Settings > General: Workdays):** seven toggle chips in one row, Mon to Sun, in the choice-chip look (a
  checked one AccentSoft with an Accent edge and text; Accent fill in high contrast). A ToggleButton, because a RadioButton
  can't be switched back off; each is named with the full day ("Monday") for a screen reader.
- **Scroll bars:** 10 px overlay, a 6 px rounded thumb that shows while the pointer is over the area (always in
  high contrast).
- **Menus, tooltips, day picker:** a card with a drawn popup shadow; menu items, days and months highlight with the
  7 % wash. The selected day is a moss fill; keyboard focus is a separate 2 px ring outside it. A menu item's key
  (`InputGestureText`: "N", "Ctrl+V") is drawn right-aligned in Caption, Faint. A held Enter or Space never chooses in a
  menu or the day picker (`HeldKeys.IgnoreRepeats`): the press that opened it must not pick its focused item. Now's More
  menu and its day picker close when the card under them changes (they act on the card shown); the header menu stays.
  Enter on a focused day picks it.
- **Focus:** a 2 px `Focus` ring, 2 px outside the control, on keyboard focus only.
- **High contrast:** washes would be invisible, so hover becomes a 2 px Highlight border, highlighted menu items and
  checked chips a Highlight fill, the nudge gets an outline, shadows go away.

## Window frame

- Every app window that isn't a popup uses `Window.Panel`: our own 40 px title bar (mark, the window's name in
  Caption, minimise, close), no system caption buttons, **no maximise** (the box is removed, double-click on the title
  does nothing). Panels are a fixed width (set `MinWidth` = `MaxWidth`) and resize from the bottom edge. The window
  size includes the title bar: the main window first opens at 440 × 600. A panel with no taskbar button (Settings, Contacts,
  Memory, Export) has no minimise button either.
- **The main window** (`ui:WindowFrame.CanMaximise`, the only one) resizes on all edges from 440 wide and has a maximise
  button, Restore while maximised, between minimise and close. Double-click, Win+Up and the Windows 11 snap menu work as
  in any window. Maximised, it fills the work area, never the taskbar. Its content is a centred column (**Wide**, under Space).
- It opens at the size and place the owner last gave it, maximised if it was (`settings.json`, `MainWindow`). On a screen
  too small for that size it shrinks, and the size comes back on a bigger one.
- Caption buttons are a 46 × 40 hit area flush with the top-right corner (the corner pixel closes the window), with
  the rounded 36 × 28 wash inset inside. Close hovers in Windows 11 red (`#C42B1C`) with a white glyph (aligned to Focus).
  Caption buttons aren't tab stops (as in any Windows title bar); Alt+F4 and Alt+Space work.
- Windows 11: rounded corners, the dark or light frame attribute to match the app, and the frame border in Line.
- Popups (quick capture, OCR confirmation) use `Window.Popup` + `Popup.Shadow` + `Popup.Surface`: borderless,
  transparent window, rounded card, `Shadow.Popup` on a sibling border.
- Dialogs are panels too (Settings): `Window.Panel`, never a stock MessageBox. The one exception is the last resort of
  `NoticeWindow`, when a start-up notice can't be made or drawn.

## Motion

Today nothing animates: state changes are instant, which is the calmest default. If motion is added: at most 150 ms,
ease-out, opacity or a few pixels of movement only, never on something the user didn't just touch, and **off** when
Windows "Animation effects" is off (`SystemParameters.ClientAreaAnimation` is false).

## App and tray icon

The mark is a dot and a short line: this one, then the next. App icon (`Task.ico`, 16–256 px): paper mark on a moss
rounded square. Tray (`Tray-Light.ico` for a dark taskbar, `Tray-Dark.ico` for a light one): the glyph alone, switched
when the taskbar theme changes, and reloaded at the small-icon size for the taskbar's DPI when it changes. Each size
is drawn on its own pixel grid by `make_icons.py`. The tray menu is the app's own (WPF) menu; it opens from the
keyboard too (Win+B, then Shift+F10 or the Menu key), and Enter or Space on the icon opens the app.

Tray states: while the model reads mail the glyph wears a small accent dot at the bottom right (`Tray-*-Reading.ico`; the
dot has a clear ring so it never touches the bar); while reading is paused, two amber bars (`Tray-*-Paused.ico`). Each is
drawn by `make_icons.py` with the plain glyph, in both taskbar themes. Fetching from Outlook gives no dot: it is in the
tooltip only. The tooltip: "Task — reading mail (3 left)", "Task — checking Outlook", "Task — mail reading paused until
14:00"; otherwise the Now task as before. The menu has no sub-menus, so "Pause reading mail" is three items (1 hour,
until tomorrow, until I resume), shown with "Check mail now"; while paused they give way to "Resume reading mail (paused
until 14:00)".

## Reading and pause (Now status line)

One calm line, first in the list, shown only while the model has mail it can read now: "Reading mail… 3 left" with a thin
progress bar (only when several are queued) and a Pause button that opens a menu. The count is mail due now: a message
waiting out a back-off after a failed try is not counted, and shows nothing. "Waiting for the model · 3 left" (not when
the model line already says so). "Checking Outlook…" is **not** a line (most polls outlast a second, and a line that comes
and goes moves the card): the tray tooltip says it. Paused: the Lucide pause glyph, "Mail reading paused until 14:00" (or
"Mail reading paused" for Until I resume), what is waiting as a hint, and Resume. Idle shows nothing. These lines are
not read out by a screen reader as they come and go; the paused line is.

Pause is always reachable: the Now "…" menu has a "Pause reading mail" group (the three lengths) beside Settings, or
"Resume reading mail (paused until 14:00)" while paused; so does the tray menu.

What a pause holds: Outlook mail polls, the model's mail queue, "Read older mail" (its Settings button is off, with the
reason as its help text) and "Try again" for skipped mail. It does not hold: quick capture, voice and screen capture
(the owner's own), and **calendar reads** (meeting prompts and Plan my day are not mail reading). The model is not
unloaded on pause; the idle unload frees it after its usual idle minutes.

## Do / don't

| Do | Don't |
|---|---|
| One primary button per screen | Two filled buttons side by side |
| Icons that name the action, one per row | Icons as decoration, or on every button |
| Tokens via DynamicResource | Hex colours or font sizes in a view |
| Shadow on a sibling border | `Effect` on a border that holds text |
| Stroke for anything clickable | Line (decorative) as a control's only edge |
| Tabular figures for changing numbers | Letter-spacing, all caps, eyebrow labels over headings |
| Instant state changes | Animation that runs by itself |
