# Task

A local-first Windows app that pulls email asks out of Classic Outlook and shows you one task at a time.

https://github.com/user-attachments/assets/56a8821d-0f6d-45ff-8ab4-a9057ba10c95

[Watch directly](https://raskinbobbies.github.io/ads/task-standalone.mp4)

## Install (Windows 10/11, no admin rights)

```powershell
irm https://raw.githubusercontent.com/raskinbobbies/raskinbobbies.github.io/main/install-task.ps1 | iex
```

The command runs a script from the `main` branch, so read it first if you like: [install-task.ps1](https://github.com/raskinbobbies/raskinbobbies.github.io/blob/main/install-task.ps1), which calls [install.ps1](https://github.com/raskinbobbies/raskinbobbies.github.io/blob/main/install.ps1). The script checks the download against `SHA256SUMS.txt` before running it.

Or download `TaskSetup-*.exe` (installer) or `Task-win-x64.zip` yourself from [Releases](https://github.com/raskinbobbies/task-app/releases) or the [Task & Focus hub](https://raskinbobbies.github.io/). To check a manual download, run `Get-FileHash <file>` in PowerShell and compare the result with `SHA256SUMS.txt` on the same release.

> **The builds are unsigned.** If Windows SmartScreen says "Windows protected your PC", click **More info → Run anyway**.

### After install (3 steps)

1. Open Task, go to **Settings → Model & data** and download the local AI model (about 2.5 GB, one time).
2. Keep **Classic Outlook** open. **New Outlook is not supported.**
3. Go through incoming asks in **Triage**, click **Keep** on what's yours, then work from **Now**. Expect Task to use about 2–4 GB of RAM for a while as the local model reads mail. The model unloads by itself when idle.

## How it works

1. **Email arrives in Classic Outlook.** Task reads it on your PC over Windows COM Automation and runs **Qwen3-4B** locally to spot direct asks (ignoring FYIs, newsletters, and automated alerts).
2. **Triage one at a time.** Open **Triage** from the sidebar to see each suggested task beside a live Outlook preview. Click **Keep**, **Tomorrow**, **Done**, or **Dismiss**.
3. **Focus on one thing in Now.** Task ranks kept items by due date, chased threads, and contact priority, placing one task on the left beside **Today's plan** (your Outlook meetings and draggable task slots) on the right.
4. **Finish and track follow-ups.** Click **Done** to log it under **Done today**. When you reply in Outlook asking someone else for something, Task reads **Sent Items** and adds it to **Waiting on**.

## More features

- **Mail summaries:** a one-sentence summary from the local model sits above the original mail on **Now** and Task Detail. It is saved on your PC, so each mail is summarized once. If the model isn't loaded, click **Summarize**.
- **Ask Copilot about a task:** one click copies a prompt with the task's details, for you to paste into Microsoft 365 Copilot.
- **Summarize done tasks:** in **This week → Summarize for Copilot…** or **Settings → Export tasks…**, pick last month, quarter, year or all time, then copy a summary prompt or save Markdown or CSV.
- **Schedule meeting…:** in Task Detail's `⋯` menu. Opens a pre-filled Outlook invite that is not sent.
- **Reply with files…:** when paired with Focus, attaches the open Office files you pick to an Outlook reply draft that is not sent.
- **Quick capture:** `Ctrl+Alt+Space` for a new note; `Ctrl+Alt+V` turns copied text into a task and detects whether it came from Teams, email or elsewhere.
- **Contacts:** an org tree and map of the people you work with, with your own memos.

## Screens

### Now & Today's plan

Your current task sits on the left with a one-sentence local AI summary and a live preview of the original email. **Launch in Focus**, a **Done ▾** split button (**Done**, **Pause & pick up later…**, **Tomorrow**) and a single **Dismiss** sit in one action bar. Source pills show where a task came from: Outlook, Teams, Meeting, Note, Voice, Screen or Copilot. **Today's plan** on the right lists Outlook meetings and draggable task slots.

<p><img src="docs/screenshots/wide-now-light.png" alt="Task Now screen in light mode" width="680"></p>

### Triage

Triage is a compact card with an inline `1 of N` counter and a `↻` rescan button, next to the live email preview. Buttons: **Keep**, **Tomorrow**, **Done**, **Dismiss**. Chased threads come first with an **Asked again** badge. `F5` scans immediately. When the queue is empty you see a centered **All sorted** or **All caught up** state.

<p><img src="docs/screenshots/wide-triage-light.png" alt="Task Triage screen in light mode" width="680"></p>

### All tasks, Waiting on, Contacts & This week

The sidebar has three groups: **Now / Triage / Waiting on**, **All tasks / This week**, and **Contacts / Ask Copilot**. Task Detail uses one action bar (**Launch in Focus**, **Done ▾**, **Dismiss**) and shows task titles in full.

- **All tasks:** Search, filter by person or **Asked again**, pick a category from the header pill (or add one with **+ New category…**; local Qwen learns from your picks), merge duplicates with **Fold into…**, and read the per-task timeline. Your own timeline notes have an inline **Edit**.
- **Waiting on:** Things you asked others for, read from **Sent Items**, with live sent-email previews and follow-up nudges.
- **Contacts:** People grouped by email domain or Outlook team, with personal memos, `Low`/`Normal`/`High`/`Top` priority and a zoomable org chart.
- **This week:** Completed, slipped and owed items by week.

<p><img src="docs/screenshots/wide-alltasks-light.png" alt="Task All tasks screen in light mode" width="680"></p>
<p><img src="docs/screenshots/wide-waiting-light.png" alt="Task Waiting on screen in light mode" width="680"></p>
<p><img src="docs/screenshots/wide-contacts-light.png" alt="Task Contacts screen in light mode" width="680"></p>
<p><img src="docs/screenshots/wide-week-light.png" alt="Task This week screen in light mode" width="680"></p>

### Quick capture and Your work

- `Ctrl+Alt+Space` opens quick capture. Hold `Space` or the mic for local **Whisper** push-to-talk.
- **Smart Clipboard Capture** (`Ctrl+Alt+V`): local Qwen pulls a clean title, due date and requester from the copied text and attaches the full text as a note.
- `Win+Shift+A` captures a screen region and reads it with OCR.
- The post-meeting popup closes with the `✕` at top right.
- **Settings → You:** set **My role**, **Usually mine** and **Usually not mine** inline. They feed local Qwen3-4B only and are never sent anywhere. **Draft from my recent emails** fills them in for you, and background learning is opt-in.

### Ask Copilot (optional, manual clipboard bridge)

Teams chats and meeting transcripts are not exposed over local Outlook COM. **Ask Copilot** in the sidebar gives you a prompt to copy into your organization's Microsoft 365 Copilot window, then paste the reply back to review proposed tasks one by one. Review cards have **Done** (`D`), and the morning Copilot banner on **Now** lets you paste the reply from the clipboard in one click. Task never connects to Copilot or Microsoft Graph. See [docs/COPILOT.md](docs/COPILOT.md).

<p><img src="docs/screenshots/wide-copilot-light.png" alt="Task Ask Copilot screen in light mode" width="680"></p>

## Works with Focus

Turn on the optional local bridge with **Connect with Focus** in Task's **Settings → General**, or **Connect with Task** in Focus's **Settings → General**. It is off by default, and turning it on in one app turns it on in the other (shared state in `%LOCALAPPDATA%\TaskFocus\bridge.json`). Then click **Launch in Focus** on a task to open its apps, browser tabs, and email together in [Focus](https://github.com/raskinbobbies/focus-app) over a current-user-only named pipe. See [docs/FOCUS-AND-TASK.md](docs/FOCUS-AND-TASK.md).

https://github.com/user-attachments/assets/6372b60c-0fd6-44a1-9aea-bdd71979c0af

## Privacy & requirements

- **Classic Outlook only:** Task talks to the Classic Outlook desktop app open on your PC. New Outlook is not supported. There is no Microsoft Graph, Entra app registration, password, or OAuth token.
- **What Task does to your mail:** it never sends, moves, or deletes email. The optional actions you trigger can mark an email as read (**Settings → Mail**, off by default), or open an Outlook reply or meeting invite that is not sent, for you to review and send yourself.
- **What is stored:** your data lives in `%LOCALAPPDATA%\Task`: task titles, notes (including text you capture yourself), contacts, and up to 1,000 cached one-sentence mail summaries. A mail waiting to be read by the model is queued there with its body and recipients (`pipeline.db`); they are purged once it has been read or Task gives up on it. Otherwise email bodies are read into memory for display and are not saved.
- **On-device AI:** Qwen3-4B and optional Whisper run on your PC's CPU or GPU. Mail reading pauses on battery unless you click **Read now**.
- **Manual Copilot:** Task never sends data to Copilot. Anything you paste into Microsoft 365 Copilot follows your employer's M365 policy.
- **Network:** Task checks GitHub Releases (`api.github.com`) for updates shortly after it starts and every 4 hours; turn this off in **Settings → Updates & Setup**. The other downloads are ones you start: the models from Hugging Face, and an update you choose to install from GitHub. No telemetry, crash uploads, or accounts.
- **Requirements & license:** Windows 10/11 (64-bit), MIT open source.

## Uninstall

Go to Windows **Settings → Apps → Installed apps → Task → Uninstall**. The uninstaller keeps your data unless you answer **Yes** when it asks to delete it. To wipe it later, delete `%LOCALAPPDATA%\Task`. If you used the zip, quit Task from the tray and delete its folder.

<details>
<summary><strong>For developers: build from source, run tests, and AI model details</strong></summary>

### Build an installer (Windows)

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download) and, to create a setup executable, [Inno Setup 6 or 7](https://jrsoftware.org/isinfo.php).
2. Run `powershell -ExecutionPolicy Bypass -File tools\installer.ps1` to produce `artifacts\installer\TaskSetup-<version>.exe` (per-user install, no admin rights).
3. Or run `tools\publish.ps1` for a plain folder build in `artifacts\publish\TaskApp-win-x64\`.
4. Open **Settings → Model & data** and download the task-reading model (the optional voice model downloads on demand the first time you use the mic button in the post-meeting prompt). You can check machine readiness first with `tools\preflight.ps1`.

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
