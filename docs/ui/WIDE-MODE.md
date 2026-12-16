# Wide mode (approved spec)

Approved by the owner on 2026-12-14 with every recommended answer (see "Owner decisions"). The build PRs, W1 to W7, follow this
file, and each one updates its own part of `DESIGN.md`. The mock is `wide.html` (open it with `#alltasks-light` and resize the
browser); `render-wide.sh` makes the PNGs.

All tasks gains the most from width. Triage gains buttons that stop moving, and Week and Plan gain less scrolling. Now, End of
day, the focus timer and From Copilot gain nothing from it and stay one centred column.

## Pictures (each `-light` and `-dark`)

| File | Shows |
|---|---|
| `wide-now`, `wide-triage`, `wide-alltasks`, `wide-week`, `wide-plan` | 1280 × 800 |
| `wide-waiting` | All tasks with a "Waiting on" row selected |
| `wide-copilot` | From Copilot: a centred column |
| `wide-weeksections` | Week in three sections: **not chosen**, kept for reference |
| `wide-alltasks1920`, `wide-alltasks920` | 1920 × 1080, and just over the breakpoint |
| `wide-alltaskslaptop` | 1280 × 672: the laptop, maximised at 150 %, less the taskbar |

## The breakpoint

- **Changed: 2026-12-16 (owner: always wide):** Task is always wide. `WideLayout.IsWide` is always true, whatever the
  window width or Windows text size, so the sidebar and every wide screen are never hidden. The first start opens at
  1160 × 720 (least 900 × 520, lowered only when the monitor's work area is smaller). A size saved by the old narrow
  window (narrower than 900) opens at 1160 × 720 instead, still fitted to the monitor. The narrow layout below is no
  longer reachable and goes in a follow-up; the rest of this section is its history.
- **Wide starts at a 900 px window** (app units, not screen pixels). It follows width only, so dragging, maximising and snapping
  all work the same. Half of a 1920 screen at 100 % is wide (960); half of the laptop at 150 % is not (640).
- It grows with Windows text size: 900 × the text scale. At 150 % text the laptop stays in one column, since two would not fit.
- **Below it, the screens are today's.** Between 440 and 900 the 392 px column stays centred and doesn't stretch. Two things do
  change at 440: the title bar gets a maximise button, and the window can be dragged wider.
- The first start opens at 440 × 600. The switch between layouts is instant, with no animation.
- **Changed: 2026-12-15 (Focus-style left navigation rail):** At and above the breakpoint (`≥ 900 × TextScale`), a `220 px` left navigation rail (`Brush.Bg`, `1 px` `Brush.Line` right border) sits beside the workspace (`ActualWidth - 220`), collapsed below the breakpoint so narrow mode is unchanged. Top items: Now (`Nav.Now`), Triage (`Nav.Triage`, count badge when > 0), All tasks (`Nav.AllTasks`), Waiting on (`Nav.Waiting`, count badge when > 0; opens All tasks on the Waiting on tab), Asked again (`Nav.AskedAgain`, amber count badge when > 0; opens All tasks on the Asked again tab), divider, Plan my day (`Nav.Plan`), This week (`Nav.Week`), End of day (`Nav.EndOfDay`); bottom pinned: Add task (`Nav.AddTask`, tooltip `Ctrl+Alt+Space`) and Settings (`Nav.Settings`). Active items show the Focus/Settings `3 × 16 px` `Brush.Accent` left bar on `Brush.AccentSoft`; the rail is one Tab stop (`TabNavigation="Once"`, arrows cycle) after the active view, and narrowing while focused on a rail item moves focus safely to the active view's main action. All tasks' list side uses `32 %` of the workspace (`280` to `440 px`), and triage's card caps to `58 %` of the pair at narrow wide widths so the mail sheet keeps room. **Changed: 2026-12-16:** Today (`Nav.Plan`) left the rail: five items, Now · All tasks · Waiting on · Contacts | This week.

## Layout per screen

| Screen | Above the breakpoint |
|---|---|
| **Now** (also the focus timer and empty states) | One card in a 560 px column, "Then" and the footer right under it. Nothing is added beside it. <br>**Changed: 2026-12-15** (the owner: wide Now looked empty beside its one card): **"Up next"** stands beside the card, on the quiet sheet triage's mail uses, its top level with the card's; the pair is 1040 px at most (card 560, gap 40, list 440; both shrink in step just over the breakpoint). It is "Then" grown longer: up to 6 tasks after the card in Now's own order, each a one-line title and the fact "Then" shows, without the asks you wait on (their own tab) or snoozed tasks; with none, "Nothing else for now." Wide, "Then" goes (its All tasks link moves to the list's heading). Click or Enter on a row opens that task's page (Back returns to Now); the card never changes. The list is one Tab stop after the card's actions, Up and Down move inside it, Narrator hears "Up next, list"; it never takes focus, and the card's keys (F, D, N…) do nothing while a row has focus. Hidden under a running focus; the card stays where it is. Crossing the breakpoint keeps focus on the card; a row's focus goes to the card's main action. Narrow is unchanged. **Refresh** (both layouts): an icon button after the header menu, "Check for new mail now" (F5), reads every source the 5-minute timer reads and wakes the reader; the power rules still apply (on battery the status line keeps its Read now). Off while a check runs or reading is paused ("Reading is paused"). <br>**Changed: 2026-12-15 (Calm wide Now canvas):** With the 220 px left sidebar beside it, wide Now fills the right-hand workspace pane with one raised `Brush.Card` surface (`#FFFFFF` light / `#272727` dark) and a centred `680 px` max-width scrollable column (`Padding 32,28,32,28`). Inside the column: a clean top bar (`"Now"` in `Text.Title` on the left; compact `Quick wins first` switch, `Refresh` (`F5`) and `•••` menu on the right — the duplicate triage link and capture footer hint hide in wide mode because the sidebar holds `Triage` and `Add task`), a borderless Hero Task block (`Text.Hero` 25/32 SemiBold title, amber `Asked again` pill, metadata, `Open in Outlook`, and a quiet 1–2 line preview of the latest timeline comment or task note when present), and the borderless **"Up next"** list tucked directly underneath behind a `1 px` `Brush.Line` hairline divider (`Margin 0,28,0,16`) with compact single-line rows (`MinHeight 36`, radius 6, right-aligned muted due/age, High Contrast safe hover). All `UpNextList` keyboard, Narrator, refresh and focus-guard behaviors stay identical; narrow Now (`< 900 px`) is unchanged.<br>**Changed: 2026-12-16 (Today joins Now):** wide Now is two columns under the top bar (`1080 px` at most; left `1.15*`, gap `32`, right `0.85*`). **Left:** the hero task with its actions in one row (Start, Done, Done for now, **Tomorrow** (`Now.Tomorrow`: snoozes to tomorrow morning in one click, `SnoozeTomorrowCommand`), **Not for me** (`Now.NotForMe`, `Button.Quiet`, key `N`), **More** (another day, effort, status, Draft a reply; keys `S` and `M`)), then **Done today** and the end-of-day wrap-up (one `PlanView` in `PlanPart.WrapUp`), so the column is never a void under the card. **Right:** **Today's plan** (one `PlanView` in `PlanPart.Schedule`): meetings as shaded blocks, task slots with urgency bars and `↑`/`↓` reorder, Won't fit today and Copy day plan for Copilot. Both views share the one `PlanViewModel`; hosted, they have no Back, no default button and no Primary (Start is the page's one), and the page scrolls, not them. The plan is made when Now comes up and remade after every action on the card (`NowViewModel.TaskChanged`) and every change elsewhere. "Up next" is gone (Today's plan lists the same tasks in time order); the card's keys do nothing while a row of Today has focus, and `U`, `C` and `Esc` there are the plan's own. The sidebar has five items (Now, All tasks, Waiting on, Contacts · This week): asking for `Screen.Plan` or `Screen.EndOfDay` while wide shows Now, with the wrap-up focused for the reminder. |
| **Triage** | Card on the left (440 px or more), mail on the right with no card of its own, 1000 px together. Same mail as today: sender, time, subject, about 6 lines and 400 characters, read live, never stored. The buttons no longer move with the mail's length. With no mail, the card stays put and the right side holds one quiet line. With Outlook closed it shows the subject, a quiet line and Open in Outlook (as built in #251). <br>**Changed: 2026-12-15** (the owner's review on the laptop, maximised at 150 %: the pair sat in the top of the window, two headings competed, the buttons wrapped and the preview showed raw `<mailto:…>`): the mail stands on a quiet sheet (the card's edge, no shadow) level with the card and down to the window's bottom, with up to 15 lines and 1,200 characters that scroll in it and Open in Outlook under them; its subject is one step below the task title (Title, Medium). The card is 500 px, wider when the four buttons need it at a large Text size (at most 62 % of the 1000), and each button is as wide as its words in one line ("Snooze till tomorrow", "Already done"); two and two in 500 when even that is too narrow (200 %). The preview drops Outlook's link targets (`Name <mailto:…>` gives Name) in both layouts. Narrow is unchanged (6 lines, 400 characters). The 8 % top stays: with the sheet reaching the bottom the pair no longer looks top-heavy. |
| **All tasks** | List on the left (32 % of the width, 340 to 440 px). The task page on a raised sheet on the right, its text at most 680 px wide and centred. |
| **Waiting on** | A tab of All tasks (in both layouts), with both kinds: the asks you sent, then your own tasks marked "Waiting on someone". An ask you sent shows Chase (the one Primary), Still waiting, Done and Drop on the right; your own waiting task shows the ordinary task page. <br>**Changed: 2026-12-15** (owner): no longer a section at the bottom of the list. All tasks has two tabs at the top, after Back and before the search: "Tasks" and "Waiting on (N)" (the count hides at 0, the tab stays). Tasks is today's list without the section; Waiting on is that section's rows in the same order with the same actions. The search and the Everyone filter narrow the open tab (and the count on the other), each tab keeps its own scroll place and selected row, "Done · Undo" and unfinished update text survive a switch, and "Include done and dropped" belongs to Tasks. Opening All tasks lands on Tasks; anything that jumps to a waiting row opens the Waiting on tab with that row selected (`AllTasksViewModel.JumpToWaiting`). <br>**Changed: 2026-12-15** (owner): a third tab, **"Asked again (N)"**, sits after "Waiting on (N)" (count hides at 0, tab stays). It is a view of open tasks chased since the owner's last action (`ChasedSinceTouched`), newest chase first; they stay in Tasks too, any owner action clears them, and `AllTasksViewModel.JumpToAskedAgain` jumps there with a row selected. Chased tasks also carry a small amber "Asked again" badge (`Pill.Badge`) on All tasks rows, the Now card (replacing the amber nudge pill's fill, with quiet who/when detail beside it) and the triage card. |
| **Week** | Done tasks in a column per day, then Slipped beside Who you owe most. A day off with nothing done gets no column (Settings, Workdays). At most 5 tasks per day, then "and N more". 1240 px at most. |
| **Plan my day** | The day and "Won't fit today" on the left, the Copilot prompt on the right, 1032 px at most. The prompt scrolls in its box, so Copy stays in view. Meeting prep still opens under its row.<br>**Changed: 2026-12-16:** wide, this screen is the right and lower parts of Now (see Now); its own page remains only below the breakpoint. |
| **From Copilot** | 560 px column. One decision at a time, so width adds nothing. |
| **End of day**, a task opened from Now | 560 px column; 680 px for the task page. |
| Settings, Contacts, Memory, Export | Small windows, as today. |

**Back** is at the window's top left on every screen but Now, also when the page under it is centred. Now, triage and From
Copilot start at a fixed share of the height (8 %), so a status line pushes the card down no more than today.

**Week is by day** (`wide-week`): it shows how the week went, and needs each done task's day, which Core already has. The
three-section option (`wide-weeksections`) was **not chosen**; don't build it.

## Selecting a task in All tasks

- A row holds only its text. Click it, or move with Up and Down, and the right side follows (after 150 ms, so a held key
  loads only the last one). "Details" is not needed.
- The row's buttons move to the task: Done (already there), Open in Outlook, Show my reply, Not yet, and the waiting actions.
- It opens with the top task selected, so the right side is never blank. With no rows it stays empty, and the list says why.
- After Done or Drop the next row is selected, and "Done · Undo" shows above the list as today.
- An unfinished update is kept per task until it is added, emptied or Task quits. Today, opening another task clears it.

## Crossing the breakpoint with a task open

| Before | After |
|---|---|
| Task page opened from All tasks, window gets wider | All tasks with that task selected, focus where it was |
| Task page opened from Now, window gets wider | The same page, centred. Back still goes to Now |
| Both sides showing, window gets narrower, focus or an unfinished update on the right | The task page. Back goes to the list |
| Same, but focus in the list | The list, scrolled to the selected row |
| Triage, Week, Plan | The same card, week or plan in the other layout; focus stays on the same button |

Search, filter, scroll position, an open Copilot panel and unfinished text all survive, because both layouts use the same view models.

## Keyboard

- **Tab order in All tasks:** Back, the three tabs (one stop, Left and Right cycle), search, Everyone, the list (one stop), Include
  done and dropped (on Tasks), then the task from top to bottom. Opening the screen focuses the selected row. **Ctrl+Tab** and
  **Ctrl+Shift+Tab** cycle all three tabs from anywhere in the list side; a screen reader hears "Tasks", "Waiting on, 3 tasks" and
  "Asked again, 2 tasks" as tabs with the selected one.
- **F6 and Shift+F6** jump between list and task. **Enter** on a row goes to the update box. Ctrl+F, `/` and E work as today.
- **Esc on the right:** empties an unfinished update, then closes the Copilot panel, then moves to the list. **Esc in the list:**
  clears the search if focus is there, then goes back to Now; it never just switches tabs. One press never does two of these.
- **Back** leaves All tasks for Now, whichever side has focus. It never steps through the tasks you looked at.
- **Triage:** the keys don't change. Tab goes through the card's buttons, Undo, then the mail and Open in Outlook.
- **Plan and Week:** left side or top first, then the rest. Week keeps Left and Right for Earlier and Later.
- A screen reader hears the two sides as "Tasks" and "Task", and the selected row's position in the list.

## Size and monitors

- `settings.json` keeps the normal size and place, and whether the window was maximised. They are saved when the owner finishes
  a drag, maximises or restores, and never when Task itself had to shrink the window.
- **The saved size no longer fits:** it shrinks to the work area and may drop to one column. The saved size is kept and comes back
  on a bigger screen. Today's `HeightFitter` does this for height; width gets the same.
- **Monitor unplugged:** the window moves to the nearest one (`ScreenPlacement.Refit`), also if it was hidden in the tray. A
  maximised window is maximised there.
- **Mixed scale:** size is kept in app units, so 1280 wide is 1280 at 100 % and at 150 %. Moving between monitors can cross the
  breakpoint; the layout switches when the drag ends.
- **The laptop at 150 %:** 1280 × 720, or 1280 × 672 above the taskbar. All tasks, Week, Plan and triage were checked at that
  size. The All tasks list and timeline scroll; the rest fit with this data.
- Maximised must not cover the taskbar (a known fault of custom WPF title bars). The maximise button should also offer the
  Windows 11 snap menu. Both need a check on the PC.

## What changes in `DESIGN.md` (each build PR does its own part)

- **Intro:** "a small, calm panel" becomes "a calm panel, small by default".
- **Window frame:** the main window resizes on all edges and has maximise and restore. Every other panel keeps today's rule.
- **Space:** a new "Wide" part with the breakpoint and the widths above (560, 680, 340 to 440, 1000, 1032, 1240).
- **Colour:** the selected list row uses AccentSoft with Accent text, like a chosen combo-box item; Highlight in high contrast.
- **Icons:** `Icon.Maximise`, `Icon.Restore`. **Controls:** one paragraph each for triage, All tasks, Week and Plan.

## PR split

| # | PR | Files | Lines | Model |
|---|---|---|---|---|
| W1 | Resize, maximise and remember the main window; content stays a centred column | `Styles/Controls.xaml`, `Icons.xaml`, `WindowFrame.cs`, `ScreenPlacement.cs`, `src/TaskApp.Ui/WorkAreaFit.cs`, `AppSettings.cs`, `MainWindow.xaml(.cs)`; tests | ~450 | opus |
| W2 | Breakpoint rule and the 560 px column | new `TaskApp.Ui/WideLayout.cs`, `MainWindow.xaml.cs`, `NowView`, `EndOfDayView`, `CopilotView`; tests | ~300 | sonnet |
| W3 | All tasks: list and task side by side, kept drafts, F6 | `AllTasksView`, `AllTasksViewModel.cs`, `TaskDetailView`, `TaskDetailViewModel.cs`, `MainWindow.xaml.cs`; tests | ~550 | opus |
| W4 | Waiting rows and reply actions on the right | `TaskDetailView`, `TaskDetailViewModel.cs`, `WaitingActions.cs`; tests | ~250 | opus |
| W5 | Triage: mail beside the card | `TriageView` | ~200 | sonnet |
| W6 | Week by day | `WeekView`, `WeekViewModel.cs`; tests | ~350 | sonnet |
| W7 | Plan in two columns | `PlanView` | ~150 | sonnet |

Until its own PR lands, a screen shows as a centred column, so `main` can ship at any point.

**Merged** (all of wide mode is on `main` as of 2026-12-15): W1 #236 and #240, W2 #246, W3 #248 and #249, W4 #250,
W5 #251, W6 #254, W7 #253. The audit PRs it was ordered with: 1 #232, 2 #229, 3 #235, 4 #244, 6 #247, 7 #228, 8 #230,
10 #231. Still to come: audit **5** (text size, checked in both layouts), then **9a**, then **9b**.

## Owner decisions (2026-12-14)

1. **Task reopens at the size it was left, maximised too, also after a restart.** Only the first start is small (440 × 600).
2. **Week shows the days in columns**, not three sections.
3. **In wide All tasks, Done moves from the row to the task on the right.** Below the breakpoint the row keeps its Done.
4. **All tasks opens with the top task selected**, so the right side isn't blank.
