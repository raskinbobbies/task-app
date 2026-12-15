# Windows test plan: automate on any Windows PC, keep the work laptop for what only it can prove

Status: plan (2026-12-10), agreed with the owner the same day. T1–T6 are built; T8 is on hold. The short work-laptop list (T7) only covers what the test PC can't prove.

## Goal

One command on a personal Windows PC runs everything a machine can check. The work laptop is left with a short manual
list: only things that depend on the work account, the company's policies or that laptop's hardware.

```
powershell -ExecutionPolicy Bypass -File tools\test-windows.ps1 -Quick     # tier 1 only: about a minute, doesn't touch the keyboard or mouse
powershell -ExecutionPolicy Bypass -File tools\test-windows.ps1            # build, unit tests, publish, UI tests against the published build
powershell -ExecutionPolicy Bypass -File tools\test-windows.ps1 -Model     # also the slow tier: real model and speech files
powershell -ExecutionPolicy Bypass -File tools\test-windows.ps1 -Model -Cpu  # the model tier with the GPU off (the laptop's fallback path)
```

**When to run it.** Not on every PR. The Mac check stays the merge gate. The owner runs the full script:

- once after a batch of merges, when the orchestrator asks (the request names the commit and goes in
  the owner's actions list);
- always before a work-laptop session, so the laptop only sees a build that passed.

The orchestrator asks for a run when a batch touched `TaskApp.App`, `TaskApp.Outlook`, hotkeys, capture or speech; it
doesn't ask for doc or Core-only batches.

Output: a pass/fail summary, plus `artifacts/test-windows/` with a screenshot and `app.log` for every failed test.
Fictional data only; nothing leaves the machine.

## What is needed first (test seams in the app)

| Seam | Why | Today |
|---|---|---|
| `TASK_DATA_DIR` environment variable overrides the data folder | Each test starts from an empty folder and never touches real tasks | Seven hard-coded `%LOCALAPPDATA%\Task` paths, and `pipeline.db` in `%LOCALAPPDATA%\TaskApp` (naming slip; fix it in the same PR, with a one-time move) |
| `--fake-mail <folder>` reads mail, flags and calendar from fixture files instead of Outlook | Sync, triage, status lines and the meeting prompt run with no Outlook installed | Built (T3a), format below |
| `--fake-model` answers extraction from a fixture | Fast tier needs no 2.5 GB model | Built (T3a): a fixed rule, below |
| `--fake-voice <wav>` feeds a WAV file as the microphone | Voice capture without speaking | Built (T5), below |
| `TASK_THEME=light\|dark` picks the theme instead of Windows' app mode | The screenshot gallery shows both themes without touching the owner's Windows setting | Built (T5) |
| Settings' "Track what I ask others" and the waiting screens (released 2026-12-13, on by default; `TASK_SHOW_WAITING` is gone and `TaskSession.ShowWaiting` now sets nothing the app reads) | UI tests and mock renders of the F7 screens | Built (S9a): `WaitingTests` (UI tier) starts Task on a Wednesday, reads a `sent.json` ask (sent after the clock starts: Sent Items is read from the start), quits, and starts again a week on, when the chase is due; the header menu always has "All tasks". S9b adds the contacts page: All tasks filter menu > "All contacts…" > the contact > "Waiting on them" |
| A fake clock (`TASK_NOW`) | Snooze, morning triage, end of day, meeting prompt timing | Built (T3a): starts at `TASK_NOW`, then runs at real speed |
| Stable `AutomationProperties.AutomationId` on every control tests touch | UI tests find controls by id, not by text | Some names, no ids |

The fakes are compiled into the app but only switch on with the flag **and** `TASK_DATA_DIR` set, so a normal start
can never use them. A test proves that (`TestSeamsTests`), and the app logs each switch it uses (`test switches: ...`
in `logs\app.log`).

### Fake mail fixtures (`--fake-mail <folder>`)

The folder holds `mail.json`, `sent.json` and `calendar.json`, all optional (a missing file means none). They are read again on
every poll, so a test can add mail while Task runs. Comments and trailing commas are allowed. Fictional data only.

```jsonc
// mail.json: like Outlook, mail received after the last read, plus flagged mail of any age
[
  { "id": "fixture-1", "from": "Sam Porter", "fromAddress": "sam.porter@example.com",
    "to": ["alex@example.com"], "cc": [], "subject": "Send the Q3 budget summary",
    "body": "Could you send it over today?", "receivedAt": "2026-12-09T09:00:00Z",
    "flagged": true, "conversationId": null, "kind": "Email" }   // kind: Email or TeamsDigest
]
// sent.json (Sent Items PR S1): same shape as mail.json, receivedAt = the time sent. "kind" is ignored: always Sent.
// from, fromAddress, to, cc and body come through as the guarded read (S6) gives them with the guard open; leave them
// out for a guard-refused read. "flagged" is ignored. Optional "plainText" (default false, as the app reads HTML or an
// unknown format): the body goes through the app's sent-mail cut, whose ">" inline rule applies only when it is true.
// Read as the "sent" source (Extract off: never queued for the model), sent after the last read only.
// Registered by the app since S2, but it reads nothing until the switch is on: put "offerDoneOnReply": true in settings.json
// (Settings > Mail & data > Sent mail), and the first read starts at that moment, so a reply must be sent after Task starts
// (receivedAt after the start time, or after TASK_NOW). It marks an open task of the same conversationId (a mail.json ask).
// The offer shows on the Now card as "You replied on this thread today · HH:mm" with Done, Not yet and "Show my reply". With no
// mailbox, "Show my reply" appends the reply's id (the sent.json "id") to opened.txt in this folder instead of opening Outlook.
// calendar.json: meetings for the meeting-end prompt (attendance: Accepted, Organizer, Tentative, ...)
[ { "id": "cal-1", "subject": "Planning", "start": "2026-12-09T09:00:00Z", "end": "2026-12-09T09:50:00Z",
    "attendance": "Accepted", "hasAttendees": true } ]
```

Only `id`, `subject`, `body` and `receivedAt` (and `start`/`end` for meetings) are required. Outlook is never touched
with this switch: no COM connection, no calendar read, and the status line's "Open Outlook" does nothing.

### Fake model (`--fake-model`)

The model counts as installed and loads at once. A message whose subject (or first body line, when there is no
subject) starts with "FYI" is not an ask; any other message is one ask: summary = subject (else first body line),
requester = sender, no due date, effort quick, confidence 0.9. It never downloads or imports, and it runs on battery
too (the real model waits for power or idle). For the status lines, a subject starting with "UNREADABLE" fails (the
message is skipped) and one starting with "BUSY" answers "retry later" (the waiting line). Changed: 2026-12-12, T3b.

While any test switch is on, the tray tooltip starts with "[test mode]" and `logs\app.log` has a `test switches:` line
for each, so a stray `TASK_NOW` can't go unnoticed.

### Fake voice (`--fake-voice <wav>`)

Only the microphone is replaced: `PushToTalkRecorder` runs on a `WavFileMicrophone` that delivers the whole file at once when
recording starts, then stays quiet until the recording stops (a file longer than the recording limit hits the limit, as a real
recording does). With `--fake-model` as well, the speech model counts as installed and the "transcript" is the text file beside
the WAV (`name.wav.txt`; no file means nothing heard, so the prompt says "Didn't catch that"). Without `--fake-model` the real
Whisper model transcribes the file: that is the model tier (T6). The meeting prompt is the only voice user. Like the other
switches it needs `TASK_DATA_DIR`, and `test switches:` in `app.log` names it.

### Theme (`TASK_THEME`)

`light` or `dark`, read like `TASK_NOW` (needs `TASK_DATA_DIR`): the brushes follow it instead of the Windows app mode
(`ThemeManager.ForceDark`). High contrast and the text size still come from Windows.

### Fake clock (`TASK_NOW`)

ISO 8601, e.g. `2026-12-09T09:00:00Z`; a value with no offset is local time. The app's clock (tasks, Now card,
triage, end of day, rituals, meeting prompt, mail pipeline) starts there and runs at real speed, so timers still fire.
Known gaps: the real model's extractor (`LlamaAskExtractor`, due dates) still reads the real clock.
Changed: 2026-12-11, T3a built these three seams. Changed: 2026-12-12, T4a: quick capture and screen capture now
stamp the app's clock (the old gap), unit-tested in `CaptureClockTests`.

## Tiers

| Tier | Runs | Tool | Time |
|---|---|---|---|
| 1. Unit | Everything in `TaskApp.sln`, including `TaskApp.App.Tests` and `TaskApp.Outlook.Tests` (Windows-only today) | `dotnet test` | ~1 min |
| 2. UI | The published `Task.exe` driven through UI Automation, with the fakes | FlaUI (UIA3) + xunit, new project `tests/TaskApp.UiTests` | ~5 min |
| 3. Model (`-Model`) | Real Qwen model and Whisper on fixture mail and WAV files; download, resume and import against a local HTTP server | `ModelTierTests` in `tests/TaskApp.UiTests` and `ModelTierTests` (trait `Tier=Slow`) in `TaskApp.UiTests`, plus the existing env-driven `ModelEvalTests` and `WhisperSpeechRecognizerTests` | ~15 min, needs the model files once |
| 4. Outlook (`-Outlook`, last) | Real classic Outlook with a throwaway mailbox, seeded by script | `tools/OutlookProbe` extended | ~5 min; on hold, needs an Office licence |

Tier 2 runs on the interactive desktop (it sends real key presses and takes over the mouse for a few minutes). It
uses its own data folder per test, and ends the app after each one. The tray icon itself isn't driven through UI
Automation (Windows 11 hides new icons in an overflow flyout): tests send Task's tray window the message a right-click
on the icon sends, then use the real menu.

Tier 4 is **on hold** (Changed: 2026-12-11). Classic Outlook needs an Office licence, and the owner has none for the
test PC; buying one is not planned. So real COM reading, flags, the To-Do folder, the calendar and the slow-read guard
are checked only on the work laptop (the work-laptop list, items 4–11). Everything else about mail runs on the test PC
through `--fake-mail`. Tier 4 comes back only if a licence turns up.

The test PC's GPU is much stronger than the laptop's, so the model tier proves answers, not speed. Speed (GPU or CPU,
minutes per 50 mails) stays a work-laptop check; `-Cpu` is meant to cover the fallback path's correctness.

**Model files (tier 3).** `-Model` needs `Qwen3-4B-Instruct-2507-Q4_K_M.gguf` (2.5 GB) and `ggml-small.en.bin` (488 MB), the
files the app downloads (URLs in `ModelCatalog.Default` and `SpeechModelCatalog.Default`; `docs/MODEL.md`). The script looks in
`TASK_MODEL_PATH` / `TASK_SPEECH_MODEL_PATH`, then `TASK_MODELS_DIR`, `%LOCALAPPDATA%\Task\models` and
`%LOCALAPPDATA%\Drop\Models\Speech`, and takes a file only when its size and SHA-256 are the pinned ones. A file it can't find
fails the tier with the name, size and URL; it never downloads. The UI model tests put the file in each test's data folder as a
hard link (no copy), so the real app finds it as if installed. The model tier also needs the GPU and a quiet desktop: the
script fails at once, before building, when `ExtractionBench` or a process named in `TASK_BUSY_PROCESSES` (a comma list of processes that must not be running, e.g. a game with strict anti-cheat; `-` for none) is running (`-Force` goes on anyway). It reads the process environment, or else the user's stored value (a shell started before the variable was set doesn't see it). With both unset or empty the script also fails at once, because it can't know what to wait for.

## What moves from the laptop guide

| Guide section | Automated (tier) | Stays on the work laptop |
|---|---|---|
| Before you start | VC++ runtime and Vulkan checks become a `tools\preflight.ps1` script (run on both machines) | Run the preflight script; hotkeys free on that laptop; Hugging Face reachable |
| 1. First launch and tray | Window shows on first start, `--background` stays hidden, tray menu items, single instance (2) | Tray icon visible with the company's taskbar settings |
| 2. Settings | Every setting saves and reloads, shortcut recording, conflicts, theme (2) | None |
| 3. Model download or import | Download, pause/resume, bad hash, import (3, local server) | Real download through the company proxy, or import if blocked |
| 4. Outlook sync and security prompt | Sync results, skipped/waiting lines, retry, guard states with a fake source (2); COM reading with a throwaway mailbox (4) | **All of it once with the work mailbox:** programmatic-access prompt, the guard, New Outlook off, real mail and flags, speed |
| 5. Now card | Done, Snooze, Not for me, Undo, keyboard, wording (2) | None |
| 6–7. Morning triage, end of day | Both rituals with the fake clock (2) | None |
| 8. Quick capture, clipboard | Hotkey opens it, text kept, clipboard capture, source app (2) | Hotkeys work with the company's security tools running |
| 9. Screen capture | Hotkey, box selection by simulated drag, text read from a known test window (2) | Works over work apps (Teams, a remote desktop window) |
| 10. Meeting prompt and voice | Prompt timing, actions saved, voice from a WAV (2, 3) | Real microphone; the prompt against the real work calendar |
| 11. Status lines | Every state, with fakes (2) | None |
| 12. Hotkeys, multi-monitor, DPI | Registration, conflicts, window placement at 100/150/200% on the test PC (2) | Docked with the office monitors |
| 13. Quit and relaunch | Quit stops everything, no process left, state survives restart (2) | None |
| Whole app | Screenshot of every screen, both themes, compared with the mocks by eye from one HTML page (2) | A 10-minute real working session at the end |

Result: the laptop guide shrinks from about 180 steps to about 25, in five groups: preflight, Outlook with the work
mailbox, hotkeys and screen capture under company security tools, real model speed (GPU or CPU, minutes per 50 mails),
real microphone and calendar.

## PRs (in order, each under ~600 lines)

| PR | Content | Model |
|---|---|---|
| T1 (built) | `TASK_DATA_DIR`, `pipeline.db` folder fix with a one-time move, `tools\test-windows.ps1` running tier 1, `tools\preflight.ps1` | sonnet |
| T2 (built) | `tests/TaskApp.UiTests` with FlaUI: launch the published build, AutomationIds, first launch, tray, single instance, quit, failure screenshots. Since T3a every launch passes `--fake-mail` and `--fake-model`, so the tests never reach Outlook or the model | sonnet |
| T3a (built) | `--fake-mail`, `--fake-model`, `TASK_NOW`; unit tests for the fixture reader, the fake model and clock parsing; UI tests that fixture mail becomes a task and the switches reach the app | opus (touches app wiring) |
| T3b (built) | Tests for sync, status lines, Now card, triage, end of day on the fakes. Built 2026-12-12: `SyncTests`, `StatusLineTests`, `NowCardTests`, `RitualTests`; AutomationIds on triage, end of day and the card title | opus |
| T4a (built) | Global hotkeys, quick capture, clipboard capture, screen capture on the fakes; the capture clock seam. Built 2026-12-12: `CaptureTests`, `ScreenCaptureTests`; the shortcuts in tests are Ctrl+Alt+F6/F7/F8, written to `settings.json` before launch (the defaults may be taken on the PC). Product bug found by these tests (PR #98 review), fixed 2026-12-12: about 3 shortcut presses in 8 right after start showed the quick capture box and a `Deactivated` event hid it again 20-40 ms later. Cause: the main window's `Activated` handler queues a focus move to its main button; when that ran after the shortcut had opened the box, `Keyboard.Focus` (Win32 `SetFocus`) activated the main window again. Queued focus moves now run only while their window is still active (`Shell/DeferredFocus`), and `OpenWithHotkey` presses once | sonnet |
| T4b (built) | Settings (each setting saves and reloads) and shortcut recording (conflicts, Esc, Backspace, blocked combos). Built 2026-12-12: `SettingsTests`; AutomationIds `Settings.*` on the switches, text boxes and `Settings.Hotkey.<Slot>` (+ `.Error`) fields. Win+L is not sent (it would lock the PC); the view model's unit tests cover it. Run results 2026-12-12: 7/7 on 4 clean runs; with a full-screen game on the desktop, runs lost tests to launch-activation timeouts (the older tests too) and, twice, to a hotkey that did not open the box (`A_recorded_shortcut...` after a restart, `Backspace_turns...`); not yet shown to be a product bug, rerun on a quiet desktop | sonnet |
| T5 (built) | Meeting prompt, `--fake-voice`, DPI and placement, screenshot gallery. Built 2026-12-13: `MeetingTests` (the prompt after a meeting and Enter saves the task; Nothing is remembered across a restart; tentative, declined, short and no-attendee meetings are skipped; Space with the fake voice writes the transcript, a missing transcript says "Didn't catch that"), `PlacementTests` (main window, quick capture, Settings and the meeting prompt inside the work area, the prompt in the bottom-right corner; a main window left off-screen comes back), `GalleryTests` (11 screens in light and dark into `artifacts/test-windows/gallery/index.html`, each next to its `docs/ui` mock). AutomationIds `MeetingPromptWindow` and `MeetingPrompt.*`. Smallest versions chosen where the plan was open: **DPI** is the scale the PC runs at (named in each failure and on the gallery page); 100/150/200 % means changing Windows' scale by hand, since a test must not change the owner's desktop and the app can't fake a monitor scale. The mock comparison is by eye, no pixel diff. Unit tests: `TestSeamsTests` (+3), `WavFileMicrophoneTests` (4). Run 2026-12-13 on the quiet desktop: 56 of 56 UI tests (7 new), see below. The meeting-prompt shot has no fake voice, so it shows the "download the speech model" state (mock `meetingneedsmodel`); its mock comparison is `meeting` | sonnet |
| T6 (built) | `-Model` tier. Built 2026-12-13: `ModelTierTests` (UI, no `--fake-model`: fixture mail with an ask and an FYI through the real Qwen model gives one task about the budget and none about the lift; the real Whisper model hears a sentence Windows' own voice speaks and the meeting prompt's box holds "venue" and "march"; the WAV is made at test time with System.Speech, none in the repo), `ModelDownloadServerTests` (no `Slow` trait: fast and loopback-only, so it runs in every `dotnet test`; `HttpListener` on 127.0.0.1 with a 3 MB fictional file, ETag, Range and If-Range: a full download with progress, a connection cut half-way then a resume that asks for `bytes=N-` with the first response's ETag and receives only the rest, a file changed on the server (If-Range fails, the whole file again, never two versions glued), a stall then a resume, wrong bytes discarded, import and its refusals). `ModelPinTests` (`TaskApp.Speech.Tests`) fails when the file names, sizes, hashes or URLs in `test-windows.ps1` or `ModelFiles.cs` drift from the catalogs. The spoken-sentence test skips when Windows has no speech voice. The script also runs the existing `ModelEvalTests` and `WhisperSpeechRecognizerTests` with the model paths set. `TaskSession.FakeModel = false` drops `--fake-model`. **Not built:** `-Cpu` (the app has no switch to turn the GPU off, so the fallback path stays a laptop check), and driving the app's own download and import buttons: the model URL is pinned in `ModelCatalog` and the app has no seam to point it at a local server, so those paths are tested at the `ModelInstaller` level (which the buttons call) | sonnet |
| T7 (built) | The work-laptop list rewritten to a 20-item work-laptop list: preflight, model download and speed, Outlook with the work mailbox (security prompt, slow-read guard, flags, To-Do, on-behalf, calendar), real microphone, hotkeys and capture under company tools, installer and SmartScreen, company policies, office monitors, one working session, log check | haiku |
| T8 (on hold: no Office licence) | Tier 4: seed a throwaway mailbox and check real Outlook reading | sonnet |

None of this can be run from the Mac. Each PR is merged on the Mac check plus a compile of the test project; the owner
runs `tools\test-windows.ps1` on the Windows PC when asked (see "When to run it") and pastes the summary. A failing run goes back to the
same session with the `artifacts/test-windows/` folder.

First Windows run (2026-12-12, Windows 11, .NET SDK 10.0.400): `test-windows.ps1 -Quick` found 2 failures in
`TaskApp.Extraction.Tests`: a CRLF checkout put `
` into the raw-string prompts and grammars (fixed with
`.gitattributes`, `eol=lf`, plus guard tests), and a test ignored `TASK_DATA_DIR`. All 8 test projects pass. The UI
tier was not run.

Quiet-desktop rerun (2026-12-13, same PC, before T5; a game, Spotify and the T3 Code window open, the owner at the PC, so
**not** a quiet desktop): `test-windows.ps1` gave tier 1 all green and the UI tier 47 of 49: `CaptureTests` 5/5, `ScreenCaptureTests`
2/2, `SettingsTests` 7/7 (the T4b flakes `A_recorded_shortcut...` and `Backspace_turns...` did not recur), `RitualTests` 3/3,
`StatusLineTests` 6/6, `StartupTests` 4/4, `MenuAndQuitTests` 5/5, `NowCardTests` 4/4, `FakeSeamTests` 2/2, `SyncTests` 2/2,
`WaitingTests` 7/9. Both `WaitingTests` failures were "Timed out waiting for the main window to be shown and active" at launch.
Two reruns of the class alone gave 6/9 and then 0/9, always that same launch timeout on different tests, and the failure
screenshots show the game window in the foreground with Task behind it. So it is the desktop, not a product bug: Task can't take
the foreground from a running game. A run is only meaningful with the game closed.

Quiet desktop (2026-12-13, same PC, 125 % display scale, game closed, after the F7 merge, head of PR #183): tier 1 all green; UI tier
55 of 56 at first. `MeetingTests` 4/4, `PlacementTests` 2/2, `GalleryTests` 1/1 (new), `WaitingTests` 9/9 (F7 on by default; no
`WaitingStartedOver` change was needed), all other classes 100 %. The one failure, `SettingsTests.A_value_Task_cant_use_shows_its_message_and_the_last_good_one_is_kept`,
failed 3 of 3 (deterministic, not a flake): since F7 is on by default the first start writes settings.json with the defaults, so
`Assert.Null(SavedText("EndOfDayAt"))` found "17:30". A test premise that #182 made stale, not a product bug; the test now accepts the
default and still checks that nothing bad was saved. After that, `SettingsTests` 7/7.

Model tier (2026-12-13, same PC, desktop GPU, 125 % scale, ExtractionBench and the game closed; an earlier run that overlapped D4's bench was discarded): `test-windows.ps1 -Model` all green. Tier 1 and the UI tier unchanged (UI 56 of 56); model tier 18 of 18 (12 since the server tests moved to tier 1): `ModelDownloadServerTests` 6/6 (all under 2 s; they now run in tier 1 instead), `ModelEvalTests` 4/4 (the eval set 215 s, the other three under 4 s), `WhisperSpeechRecognizerTests` real-model 3/3 (3 to 5 s each), `ModelTierTests` 2/2 (ask and FYI 17 s, spoken sentence 36 s). The model files came from `task-scratch\models` (Qwen) and Drop's `Models\Speech` folder (the same SHA-256 as the pinned Whisper file).

First UI tier run (2026-12-12, same PC, T3b): the 11 T2/T3a UI tests passed as they were; the 15 T3b tests passed
three runs in a row, then the full `test-windows.ps1` (all tiers, 26 UI tests) passed.

## Owner decisions (answered 2026-12-10)

1. Classic Outlook: not installed on the test PC, and the owner has no personal Office licence (2026-12-11), so
   it stays uninstalled. Tier 4 and T8 are on hold; real Outlook is a work-laptop check.
2. Tier 2 may take over the keyboard and mouse, but the full script is not run on every PR (see "When to run it").
3. The test PC is Windows 11 with a dedicated GPU much stronger than the laptop's.
