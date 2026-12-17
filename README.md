# Task

A local-first Windows app that pulls email asks out of Classic Outlook and shows you one task at a time.

[![Watch the Task workflow video](docs/ads/task-standalone-poster.png)](https://raw.githubusercontent.com/raskinbobbies/raskinbobbies.github.io/main/ads/task-standalone.mp4)
[Watch the Task video (20s MP4)](https://raw.githubusercontent.com/raskinbobbies/raskinbobbies.github.io/main/ads/task-standalone.mp4) · [Watch Task + Focus together (25s MP4)](https://raw.githubusercontent.com/raskinbobbies/raskinbobbies.github.io/main/ads/task-focus-combined.mp4)

## Install (Windows 10/11, no admin rights)

```powershell
irm https://raw.githubusercontent.com/raskinbobbies/raskinbobbies.github.io/main/install-task.ps1 | iex
```

Or download `TaskSetup-0.1.0.exe` / `Task-win-x64.zip` from [Releases](https://github.com/raskinbobbies/task-app/releases) or the [Task & Focus hub](https://raskinbobbies.github.io/). Because builds are unsigned, Windows SmartScreen may ask you to click **More info → Run anyway**.

## How it works

1. **Email arrives in Classic Outlook.** Task reads it locally over Windows COM Automation and runs on-device **Qwen3-4B** to spot direct asks (ignoring FYIs, newsletters, and automated alerts).
2. **Triage one at a time.** Open **Triage** from the sidebar to see each suggested task beside a live Outlook preview. Click **Keep**, **Tomorrow**, **Done**, **Dismiss**, or **Not for me** (which teaches the local filter to skip similar asks).
3. **Focus on one thing in Now.** Task ranks kept items by due date, chased threads, and contact priority, placing one task on the left beside **Today's plan** (your Outlook meetings and draggable task slots) on the right.
4. **Finish and track follow-ups.** Click **Done** to log it under **Done today**. When you reply in Outlook asking someone else for something, Task reads **Sent Items** and adds it to **Waiting on**.

Actions in Task leave your Outlook inbox untouched by default. Task never sends, edits, moves, or deletes mail. The only optional Outlook write is **Mark email as read in Outlook** on triage or completion, which is off by default in **Settings → Mail**.

## Screens

### Now & Today's plan

Your current task sits on the left with a live in-memory email preview, an optional 1–2 sentence local Qwen summary, and quick actions (**Launch in Focus**, **Done**, **Done for now**, **Tomorrow**, **Not for me**). **Today's plan** sits on the right with Outlook meetings and draggable task slots.

<p><img src="docs/screenshots/wide-now-light.png" alt="Task Now screen in light mode" width="680"></p>

### Triage

Sort incoming Outlook asks one at a time beside the live email preview. Chased threads appear first with an **Asked again** badge; press `F5` anytime for an immediate scan.

<p><img src="docs/screenshots/wide-triage-light.png" alt="Task Triage screen in light mode" width="680"></p>

### All tasks, Waiting on, Contacts & This week

- **All tasks:** Search, filter by person or **Asked again**, assign categories from the header pill (local Qwen learns to auto-assign them from your past picks), merge duplicates with **Fold into…**, and inspect the per-task timeline.
- **Waiting on:** Tracks things you asked others for from **Sent Items**, with live sent-email previews and follow-up nudges.
- **Contacts:** Groups people by email domain or Outlook team in a list view (with personal memos and `Low`/`Normal`/`High`/`Top` priority) and a zoomable org chart.
- **This week & quick capture:** Reviews completed, slipped, and owed items by week. Press `Ctrl+Alt+Space` to add a task, `Ctrl+Alt+V` to capture from clipboard, or use the post-meeting popup (with optional local Whisper voice-to-text).

<p><img src="docs/screenshots/wide-alltasks-light.png" alt="Task All tasks screen in light mode" width="680"></p>
<p><img src="docs/screenshots/wide-waiting-light.png" alt="Task Waiting on screen in light mode" width="680"></p>
<p><img src="docs/screenshots/wide-contacts-light.png" alt="Task Contacts screen in light mode" width="680"></p>
<p><img src="docs/screenshots/wide-week-light.png" alt="Task This week screen in light mode" width="680"></p>

### Ask Copilot (optional, manual clipboard bridge)

Teams chats and meeting transcripts are not exposed over local Outlook COM. **Ask Copilot** in the sidebar gives you a prompt to copy into your organization's Microsoft 365 Copilot window, then paste the reply back to review proposed tasks one by one. Task never connects to Copilot or Microsoft Graph. See [docs/COPILOT.md](docs/COPILOT.md).

<p><img src="docs/screenshots/wide-copilot-light.png" alt="Task Ask Copilot screen in light mode" width="680"></p>

## Works with Focus

Turn on the optional local bridge in **Settings** in either app (off by default; toggling it in one app automatically syncs it to the other) to click **Launch in Focus** on any task and open its apps, browser tabs, and email together in [Focus](https://github.com/raskinbobbies/focus-app) over a current-user-only named pipe. See [docs/FOCUS-AND-TASK.md](docs/FOCUS-AND-TASK.md).

[![Watch Task & Focus together](docs/ads/task-focus-combined-poster.png)](https://raw.githubusercontent.com/raskinbobbies/raskinbobbies.github.io/main/ads/task-focus-combined.mp4)
[Watch the combined workflow video (25s MP4)](https://raw.githubusercontent.com/raskinbobbies/raskinbobbies.github.io/main/ads/task-focus-combined.mp4)

## Privacy & requirements

- **Local Classic Outlook COM (read-only by default):** Talks only to the Classic Outlook desktop app open on your PC ("New Outlook" is not supported). No Microsoft Graph, Entra app registration, passwords, or OAuth tokens.
- **On-device AI & local storage:** Qwen3-4B and optional Whisper run on your laptop's CPU/RAM (paused on battery unless you click *Read now*). Tasks and notes live in `%LOCALAPPDATA%\Task`; email bodies stay strictly in memory.
- **Manual Ask Copilot:** Task never sends data to Copilot. Anything you paste into Microsoft 365 Copilot follows your employer's M365 policy.
- **Network & license:** Only user-triggered model downloads and GitHub Releases update checks (fixed URLs, SHA-256 verified). No accounts, telemetry, or crash uploads. Windows 10/11 (64-bit), MIT open source.

<details>
<summary><strong>For developers: build from source, run tests, and AI model details</strong></summary>

### Build an installer (Windows)

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download) and, to create a setup executable, [Inno Setup 6 or 7](https://jrsoftware.org/isinfo.php).
2. Run `powershell -ExecutionPolicy Bypass -File tools\installer.ps1` to produce `artifacts\installer\TaskSetup-<version>.exe` (per-user install, no admin rights).
3. Or run `tools\publish.ps1` for a plain folder build in `artifacts\publish\TaskApp-win-x64\`.
4. Open **Settings** and download the task-reading model (the optional voice model downloads on demand the first time you use the mic button in the post-meeting prompt). You can check machine readiness first with `tools\preflight.ps1`.

### Build and test

```
dotnet build TaskApp.Mac.slnf && dotnet test TaskApp.Mac.slnf --no-build
```

`TaskApp.Mac.slnf` covers everything except the WPF app, so it builds and tests on Windows, macOS, and Linux. The WPF app and its tests require Windows (`dotnet build TaskApp.sln`). `global.json` pins the .NET 10 SDK.

On Windows, `powershell -ExecutionPolicy Bypass -File tools\test-windows.ps1 -Quick` builds and runs every non-UI, non-model test project. Slower test tiers (real model, real UI) are documented in [docs/WINDOWS-TEST-PLAN.md](docs/WINDOWS-TEST-PLAN.md). Architecture and screen specs live in [docs/PLAN.md](docs/PLAN.md) and [docs/ui/](docs/ui/README.md).

### Local AI models

Task runs **Qwen3-4B-Instruct-2507 (Q4_K_M)** (~2.5 GB, Apache-2.0) via [llama.cpp](https://github.com/ggml-org/llama.cpp) / LLamaSharp for task extraction (downloaded from **Settings**), and **Whisper small English** (`ggml-small.en.bin`, MIT) via [whisper.cpp](https://github.com/ggml-org/whisper.cpp) for post-meeting voice capture (downloaded on demand when you first click the mic button). Neither model is bundled. Full sizes, URLs, and SHA-256 hashes are in [docs/MODEL.md](docs/MODEL.md).

</details>

## License

[MIT](LICENSE). The Inter fonts in `src/TaskApp.App/Assets/Fonts` are licensed under the SIL Open Font License ([LICENSE-Inter.txt](src/TaskApp.App/Assets/Fonts/LICENSE-Inter.txt)). Icons are from Lucide under the ISC license ([LICENSE-lucide.txt](src/TaskApp.App/Assets/Icons/LICENSE-lucide.txt)).
