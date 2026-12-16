# Task

**Turn a noisy inbox into one clear thing to do next — privately, right on your Windows PC.**

Task reads your Outlook mail, Teams digests, and calendar meetings on your own computer, pulls out the things people asked you to do, and shows you **one task at a time**. No cloud AI, no accounts, and nothing ever leaves your PC.

<p>
  <img src="docs/screenshots/wide-now-light.png" alt="Task's Now screen with the left sidebar, one current task, and the Up next list below it" width="680">
</p>

## Why Task?

Work rarely arrives as a neat to-do list. It arrives as half-buried requests in email threads, Teams message digests, meeting follow-ups, and quick hallway asks. By 10 a.m. it is easy to lose track of what you promised — or freeze staring at a long list of everything at once.

Task was built for an ADHD workstyle, and works well for anyone whose day is driven by email and chat:

- **One card instead of a wall of tasks.** Open Task and see what matters right now, plus the next couple of items. Everything else stays out of the way until you ask for it.
- **No manual copying from email.** Task spots new asks in your inbox and checks your Sent Items to track things you are waiting on others for.
- **Built for real work laptops.** Your emails stay on your machine. The AI runs locally inside the app, with no cloud service in the middle.

---

## A day with Task

### 1. Morning triage
New asks from your Outlook email (including Teams missed-activity emails if enabled in Outlook) show up one at a time; live Teams chats and meetings can be brought in through **From Copilot** rather than reading Teams directly. You see the suggested task on the left and the original message on the right, so you can decide in seconds: **Keep**, **Snooze**, **Not for me**, or **Already done**.

<p>
  <img src="docs/screenshots/wide-triage-dark.png" alt="Morning triage: task card on the left, original email preview on the right" width="680">
</p>

### 2. Focus on one thing
The **Now** screen keeps your attention on a single task, with **Start 10 min**, **Done**, **More** (snooze, effort, status, or reply helper), and **Open in Outlook** plus **Latest in thread** on email tasks. If someone follows up before you get to a task, an amber **Asked again** badge highlights it right on the card; you can also press the **Refresh** button (`F5`) in the header anytime to check for new mail and update your list. The left sidebar keeps your other views one click away, and an **Up next** list sits quietly below the current task — when you finish or snooze it, the next item steps up.

### 3. Everything in one place — including what you're waiting on
Open **All tasks** whenever you want the full picture: search, filter by person, start any open task right away with **Start 10 min**, or add progress notes to a task's timeline. Task also watches your **Sent Items** for replies you send on open tasks, adding automatic progress updates — and offering a one-click **Done** confirmation when a reply sounds like you wrapped it up. From the sidebar, switch to **Waiting on** to track things you asked *other people* for (with **Open sent email**, **Latest in thread**, **Open reply** once they write back, and a nudge when it is time to follow up), or open **Asked again** to see every task where someone has chased you.

<p>
  <img src="docs/screenshots/wide-alltasks-light.png" alt="All tasks: left sidebar with Waiting on and Asked again counts, searchable task list in the middle, and selected task with Start 10 min and update timeline on the right" width="680">
</p>

### 4. Capture anything in two seconds
- Press **`Ctrl+Alt+Space`** anywhere on Windows to type a quick task.
- Press **`Ctrl+Alt+V`** to turn whatever you just copied into a task.
- Record meeting follow-ups early right from **Today**, or wait for the short **post-meeting prompt** that appears after a calendar meeting ends (for tentative meetings, Task checks whether you attended first). You can type or speak follow-ups — voice transcription runs locally on your PC.

### 5. Plan your day and wrap up your week
- **Today** brings your day plan and end-of-day wrap-up into one screen: it fits open tasks around your calendar meetings, lets you record meeting actions early, shows what you finished today, and carries open items over to tomorrow in one click.
- **This week** shows what got done (with clickable completed tasks to open their details), what slipped, and why — without making you reconstruct your week from memory.

<p>
  <img src="docs/screenshots/wide-today-dark.png" alt="Today screen in dark theme: remaining schedule with meetings and tasks on the left, done today and carry-over wrap-up on the right" width="680">
</p>

### 6. Optional Microsoft 365 Copilot helper
If you use Microsoft 365 Copilot at work, Task can prepare a prompt for you to copy into Copilot, then turn the answer you paste back into proposed tasks or updates. You approve each one before it is added.

<p>
  <img src="docs/screenshots/wide-copilot-dark.png" alt="Proposed task from a pasted Copilot answer with Keep or Dismiss buttons" width="520">
</p>

---

## Works with Focus

Morning triage in Task; during the day, press **Start 10 min** in Task to open that task's workspace and email in [Focus](https://github.com/raskinbobbies/focus-app) over a local-only connection on your PC — optional and off by default in both apps. See [Using Focus and Task together](docs/FOCUS-AND-TASK.md).

---

## Your data stays on your PC

Task is designed so you can use it with real work email without sending anything to a third-party server:

- **100% local AI.** The language model and voice-to-text model run directly inside the app on your PC. There is no cloud API, no sign-in, no analytics, and no crash uploads.
- **Only two optional downloads.** Nothing is downloaded in the background. When you click download in **Settings**, Task fetches the local task-reading AI file; the local voice-to-text file is downloaded only when you first press the microphone button in the post-meeting prompt. Both come from fixed addresses and are verified with a SHA-256 checksum.
- **No hidden Copilot or cloud access.** Task never connects to Microsoft 365 Copilot or Microsoft Graph, and never reads Copilot's local files. The Copilot helper only uses what you explicitly copy and paste. Task only reads your clipboard when you press **Paste** or use **`Ctrl+Alt+V`**. See [docs/COPILOT.md](docs/COPILOT.md).
- **Stored locally.** All of your tasks and settings stay in a local folder on your Windows user profile (`%LOCALAPPDATA%\Task`).
- **Live email previews aren't stored.** In triage, the email preview is read live from Outlook and not saved to disk.
- **Optional local Focus bridge.** Off by default. If you turn on the Focus option in **Settings**, pressing **Start** sends the task's ID, title, and email ID to Focus on the same PC over a local user-only named pipe — nothing leaves your PC.

---

## What you need

- **Windows 11 (64-bit)** (Windows-only app).
- **Classic Outlook for Windows** (the desktop Outlook app — "New Outlook" does not expose the local Outlook interface Task reads).
- **Appearance** in **Settings** (**Match Windows**, **Light**, or **Dark**), full sidebar layout, and a quiet **system tray** icon (with optional start at sign-in).

## Install

Download from the [Task + Focus download page](https://raskinbobbies.github.io/) or directly from GitHub [Releases](https://github.com/raskinbobbies/task-app/releases) (no admin rights required; because the app is unsigned, Windows SmartScreen may ask you to choose **More info → Run anyway**):

- **`Task-win-x64.zip`** — portable version. Unzip it anywhere and run `Task.exe`.
- **`TaskSetup`** (`.exe`) — per-user installer with a Start menu shortcut and optional start at sign-in.

Or build it from source below.

---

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
