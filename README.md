# Task

Task is a Windows app that finds the asks in your work mail, Teams digests and meetings, and shows you one thing to
do now. It runs on your machine. Nothing is sent anywhere.

<p>
  <img src="docs/ui/wide-now-light.png" alt="Task's Now screen: one task, two more below it" width="640">
  <img src="docs/ui/now-dark.png" alt="The same screen in the narrow window, dark theme" width="220">
</p>

## What it is for

Too many items, things getting forgotten, trouble starting. Task was built for an ADHD workstyle, but it suits anyone
whose work arrives as a stream of mail and chat. It reads what came in, picks out the asks, ranks them, and shows one
card: what to do now, and the next two. Everything else is one click away.

## Privacy

- **The model runs inside the app** ([llama.cpp](https://github.com/ggml-org/llama.cpp) through LLamaSharp). There is
  no cloud API, no telemetry and no crash upload.
- The only network calls Task makes are the two model downloads (Qwen and Whisper), only when you ask for them, from
  fixed addresses, checked against a SHA-256 hash.
- Task never calls Microsoft 365 Copilot or the Graph API, and never reads Copilot's or Microsoft 365's local files.
  The one link to Copilot is your clipboard: Task shows a prompt, you press Copy, and you paste it into Copilot
  yourself. Task reads the clipboard only when you press Paste or use the clipboard-capture hotkey (Ctrl+Alt+V). See [docs/COPILOT.md](docs/COPILOT.md).
- All data stays in `%LOCALAPPDATA%\Task`.
- Test data in this repo is fictional.

## Features

- **Now.** One task, with a start button, Done and More. The next two are below it.
- **Morning triage.** New asks from mail and Teams come one at a time: Keep, Snooze, Not for me or Already done.
  The card shows the sender and the first lines of the mail, read live from Outlook and not stored.
- **All tasks.** Every open task, search, a filter by person, status and a history of updates per task.
- **Waiting on.** Things you asked others for, and a nudge when it is time to chase.
- **Week and End of day.** What got done, what slipped and why, and a short wrap-up. Plan my day suggests what fits
  around your meetings.
- **Quick capture.** A global hotkey (Ctrl+Alt+Space) for typed or spoken notes, and Ctrl+Alt+V to capture what is on the clipboard. Speech runs on the device
  ([whisper.cpp](https://github.com/ggml-org/whisper.cpp)).
- **Copilot bridge.** Copy a prompt for Copilot and paste its answer back as proposed tasks or updates. You approve
  each one.
- **Sources.** Classic Outlook mail (read through COM), Teams message digests that arrive as Outlook mail, calendar
  meetings, quick capture.
- **Tray.** Task runs in the tray and starts there at sign-in if you want. It works in a narrow window or a wide one,
  light or dark.

<p>
  <img src="docs/ui/wide-triage-dark.png" alt="Morning triage: a task card on the left, the mail it came from on the right" width="420">
  <img src="docs/ui/wide-alltasks-light.png" alt="All tasks: a list on the left, one task's page with its timeline on the right" width="420">
</p>
<p>
  <img src="docs/ui/wide-copilot-dark.png" alt="A task proposed from a pasted Copilot answer: Keep or Dismiss" width="420">
</p>

## Status

A personal project. Windows only (x64); tested on Windows 11. It is built for classic Outlook; new Outlook has no COM interface.
There are no releases yet.

## Install

Build from source (below). The setup is unsigned, so Windows SmartScreen shows "Windows protected your PC": choose
More info, then Run anyway.

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download) and, to make a setup file,
   [Inno Setup 6 or 7](https://jrsoftware.org/isinfo.php).
2. `powershell -ExecutionPolicy Bypass -File tools\installer.ps1` builds `artifacts\installer\TaskSetup-<version>.exe`.
   It installs per user and needs no admin rights.
3. Or `tools\publish.ps1` makes a plain folder build in `artifacts\publish\TaskApp-win-x64\`.
4. Open Settings, then download the model. Check the machine first with `tools\preflight.ps1`.

## Build and test

```
dotnet build TaskApp.Mac.slnf && dotnet test TaskApp.Mac.slnf --no-build
```

`TaskApp.Mac.slnf` is everything except the WPF app, so it builds and tests on Windows, macOS and Linux. The WPF app
and its tests need Windows: `dotnet build TaskApp.sln`. `global.json` pins the .NET 10 SDK.

`powershell -ExecutionPolicy Bypass -File tools\test-windows.ps1 -Quick` builds and runs every test project on a
Windows PC. The slower tiers (real model, real UI) are described in [docs/WINDOWS-TEST-PLAN.md](docs/WINDOWS-TEST-PLAN.md).
Task's design is in [docs/PLAN.md](docs/PLAN.md); the screens are in [docs/ui/](docs/ui/README.md).

## The model

Task uses Qwen3-4B-Instruct-2507, Q4_K_M, which is about 2.5 GB (Apache-2.0), and Whisper small English
(`ggml-small.en.bin`, MIT) for speech. Task does not ship them: Settings downloads each one when you ask. Details,
sizes and hashes are in [docs/MODEL.md](docs/MODEL.md).

## License

[MIT](LICENSE). The Inter fonts in `src/TaskApp.App/Assets/Fonts` are under the SIL Open Font License
([LICENSE-Inter.txt](src/TaskApp.App/Assets/Fonts/LICENSE-Inter.txt)). The icons are from Lucide (ISC)
([LICENSE-lucide.txt](src/TaskApp.App/Assets/Icons/LICENSE-lucide.txt)).
