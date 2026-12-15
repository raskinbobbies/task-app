# Task

Local-first work task triage for Windows. Read `docs/PLAN.md` first (product, hard rules, PR plan).

## Hard rules

- Task itself sends no work data anywhere: no cloud APIs (no Copilot or Graph), telemetry or crash upload. The model
  runs in-process. The one link to the owner's Microsoft 365 Copilot is the clipboard, driven by the owner: a prompt
  the owner copies out of Task carries task data into the employer's tenant by the owner's action, never Task's. Task
  never opens a Copilot link with a prefilled prompt and never reads Copilot or Microsoft 365 local files or caches
  (`docs/COPILOT.md`). When the optional Focus setting (`OpenFocusOnStart`, off by default) is turned on, pressing Start
  sends the task's ID, title, and email ID over a local current-user-only named pipe to Focus on the same PC (nothing
  leaves the PC).
- Test data is fictional. Never put real emails, names or company details in the repo.

## Layout

| Project | Target | Runs on Mac? |
|---|---|---|
| `src/TaskApp.Core` | net10.0 | Yes |
| `src/TaskApp.Extraction` | net10.0 | Yes (llama.cpp uses Metal on Mac) |
| `src/TaskApp.Ui` (view models, Core wiring, no WPF) | net10.0 | Yes |
| `src/TaskApp.Outlook` | net10.0-windows | Builds only |
| `src/TaskApp.App` (WPF) | net10.0-windows | Builds only |
| `tests/*` | match their project | Core and Extraction tests run on Mac |

`Contracts.cs` in Core is the shared contract between sources, extraction and core. Change it only in a PR that
says so in its title.

Namespaces start with `TaskApp.` (a namespace called `Task` would clash with `System.Threading.Tasks.Task`).

## Start-up

Starting `Task.exe` opens and activates the main window. `Task.exe --background` starts in the tray only, and does
nothing if Task is already running: any autostart entry (sign-in, installer, scheduled task) must pass it.
`Task.exe --quit` asks the running Task to quit through its single-instance pipe and exits (it starts nothing if none
runs); the installer and uninstaller use it.
When Windows asks to sign out, shut down or restart, Task says yes but stays open, and quits when the session really
ends (`SessionEnd`), so a cancelled restart leaves it running. Restart Manager's close goes the same way.

## Check

```
export PATH="$HOME/.dotnet:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1
dotnet build TaskApp.Mac.slnf && dotnet test TaskApp.Mac.slnf --no-build
```

`TaskApp.Mac.slnf` is everything except the WPF app. The WPF app builds on Mac only with the official Microsoft SDK
in `~/.dotnet` (`dotnet build TaskApp.sln`). `global.json` pins the .NET 10 SDK (install it side by side with
`dotnet-install.sh --channel 10.0 --install-dir ~/.dotnet`); the Homebrew SDK can't build WPF. GitHub Actions CI is off in this private repo (billing, 2026-12-10); it runs on the public mirror (`tools/export-public.sh`, a fresh-history snapshot) on each export push, so a red run there is news here. The local check above stays the merge gate here: paste its summary lines into every PR body. Windows-only tests (`TaskApp.App.Tests`) are run by the owner on the laptop. Anything Windows-only that the local check can't prove (UI, Outlook COM, hotkeys) goes in the PR body
under "Owner to check on Windows" as a short checklist.

## Windows tests

On a Windows PC, `powershell -ExecutionPolicy Bypass -File tools\test-windows.ps1 -Quick` builds and runs every test
project, results in `artifacts/test-windows/`. `powershell -ExecutionPolicy Bypass -File tools\preflight.ps1` checks a
PC before running the app. `-Model` adds the slow tier (real Qwen and Whisper files; trait `Tier=Slow`; it never downloads a model, and fails at once while `ExtractionBench` or a process in `TASK_BUSY_PROCESSES` runs, unless `-Force`; `TASK_BUSY_PROCESSES` is a comma list of processes that must not be running, `-` for none, read from the process environment or else the user's stored value; `-Model` refuses to run while both are empty). The local-server download tests run in every `dotnet test`. The tiers and PR plan are in `docs/WINDOWS-TEST-PLAN.md`. All data paths come from `AppPaths.DataDir` (Core), which `TASK_DATA_DIR` overrides. Test switches `--fake-mail <folder>`,
`--fake-model` and `TASK_NOW` (`TaskApp.Ui.Testing`) work only when `TASK_DATA_DIR` is set; formats in the test plan.
Source is LF everywhere (`.gitattributes`): prompts and grammars are raw strings, so a CRLF checkout would change what the model sees.

## Publish

`tools/publish.sh` (Mac, official SDK) or `tools/publish.ps1` (Windows) makes a self-contained win-x64 folder build in
`artifacts/publish/TaskApp-win-x64/` (profile `src/TaskApp.App/Properties/PublishProfiles/win-x64.pubxml`). Folder,
not single-file (the llama.cpp/whisper.cpp native DLLs sit under `runtimes/`), no trimming. `artifacts/` is ignored.

## Install

`tools\installer.ps1` (Windows) publishes, then runs Inno Setup 6/7 (per user: `INNO_SETUP` or
`%LOCALAPPDATA%\Programs\Inno Setup 7`) on `installer/Task.iss`. It writes `artifacts/installer/TaskSetup-<version>.exe`;
the version is `<Version>` in `TaskApp.App.csproj`. The setup installs per user to `%LOCALAPPDATA%\Programs\Task` (no
admin), adds a Start menu entry and an optional `HKCU\...\Run` value `Task` = `"...\Task.exe" --background`.
Over a running Task it runs the installed `Task.exe --quit`, waits up to 30 s for it to go, falls back to Restart
Manager, and stops before any file changes (message, non-zero exit) if Task is still there. A Task running from another
folder (a folder build, or no install yet) can't be asked: setup stops at once and says to quit it from the tray. An
upgrade replaces the folder whole (a fresh install into a non-empty folder leaves other files alone); if an upgrade is
cancelled or fails part-way, the old files are gone and running setup again repairs it. A silent run starts Task again
with `--background` if it was running or starts at sign-in. An older setup refuses to replace a newer install unless run
with `/ALLOWDOWNGRADE=1`. Uninstall quits Task after the "Are you sure?" box, and keeps `%LOCALAPPDATA%\Task`
unless the owner answers Yes (silent: `/DELETEDATA=1`). `-TestBuild` makes a setup with its own AppId, folder, Start menu
entry and Run value (autostart off by default). It does **not** move the data: the app uses `%LOCALAPPDATA%\Task` unless
`TASK_DATA_DIR` is set, so set that before starting anything from a test install; `--quit` reaches any running Task
(of the same Windows session), so close the owner's first. Unsigned: SmartScreen shows
"Windows protected your PC", More info, Run anyway.

Settings > General has the switch "Start Task in the tray when I sign in" (`SignInStartViewModel`, Ui). It reads the
`Run` value each time Settings opens (nothing in settings.json) and writes or deletes the same value the installer
does: `"<this Task.exe>" --background`. Which value: `SignInStart.ValueNameFor` takes it from the install folder,
`Task-InstallerTest` gives `TaskInstallerTest` and any other folder (installed, or a folder build) gives `Task`; so a
`-TestBuild` install never touches the real entry, while a folder build shares the real slot. `InstallerScriptTests`
fails if `installer/Task.iss` and `SignInStart` drift apart (rename one, rename both). A value that starts another
Task.exe leaves the switch off with a muted "Starts a different copy of Task: <path>"; turning it on replaces it. A
value Windows has turned off (Task Manager > Startup, `...\Explorer\StartupApproved\Run\<name>`, first byte odd) also
reads as off, and turning the switch on clears that mark. A registry that policy blocks gives a quiet line, the switch
goes back and the General tab shows its problem dot. Only a process named `Task.exe` can use the switch. With
`TASK_DATA_DIR` set (UI tests, test installs) Settings uses a file `autostart-test.json` in the data folder instead of
the Run key, so a test can never write the real entry. The installer's checkbox follows the Run value on an upgrade
(Inno would otherwise reuse last time's tick and undo the switch), an unticked box only deletes an entry that starts
this install's Task.exe, and uninstall removes that entry whether or not the box was ticked.

## Public mirror

The public repo is a fresh-history snapshot of `main`, not a clone: `tools/export-public.sh <empty-dir>` extracts
`git archive HEAD`, drops what only describes the owner's process (`docs/handoffs/`, `docs/OWNER-ACTIONS.md`,
`docs/LAPTOP-TEST.md`, `docs/SETTINGS-REVIEW.md`, `docs/ui/AUDIT-*.md`, `.claude/`, `.github/pull_request_template.md`)
and fails on a denied term (a game name, local user paths, any email outside fictional domains, any term in the file
`TASK_PUBLIC_DENY` names) or a link into a dropped path. Don't link to those paths from a file that stays. The owner's
name never goes in the tree: test data uses invented people. `TASK_BUSY_PROCESSES` names the processes the
model tier of `tools/test-windows.ps1` waits for (see Windows tests).

## Reusing Drop

The owner's Windows notes app `raskinbobbies/Drop` (WPF, .NET) has working quick capture, global hotkeys, tray,
single instance, reminders, local speech models and an installer. Port what you need (read it with `gh` or a
shallow clone in your own scratch folder); don't take a dependency on it.
