; Task setup: per-user (no admin, no UAC), one fixed program folder, data left alone.
; Built by tools\installer.ps1 from the folder build in artifacts\publish\TaskApp-win-x64. Compile by hand:
;   ISCC /DPublishDirectory=... /DOutputDir=... /DAppVersion=0.1.0 installer\Task.iss
; Settings has the same start-at-sign-in switch: the app derives the Run value from its install folder
; (SignInStart.ValueNameFor in TaskApp.Ui), so FolderName and RunValueName below must stay in step with it;
; InstallerScriptTests checks that.
; /DTestBuild swaps every name this script owns (AppId, folders, Start menu entry, Run value) for test ones, so a
; throwaway install can never touch a real one. Nothing here makes a network call or bundles a model.
#ifndef PublishDirectory
  #error PublishDirectory is required
#endif
#ifndef OutputDir
  #error OutputDir is required
#endif
#ifndef AppVersion
  #error AppVersion is required (tools\installer.ps1 reads it from TaskApp.App.csproj)
#endif

; The app's single-instance mutex (SingleInstance.cs, "Local\" + Name). Setup waits for it to go.
#define InstanceMutex "TaskApp.SingleInstance.0E5B7C1A"

; Inno's uninstall registry key for this AppId: it exists while an install of this Task is registered.
#define UninstallKeyFor(Id) "Software\Microsoft\Windows\CurrentVersion\Uninstall\" + StringChange(Id, "{{", "{") + "_is1"

#ifdef TestBuild
  #define AppId "{{8C2A6F4D-17B3-4E95-A0D8-3B5E91C47F26}"
  #define AppTitle "Task (installer test)"
  #define FolderName "Task-InstallerTest"
  #define DataFolderName "Task-InstallerTest-Data"
  #define RunValueName "TaskInstallerTest"
  #define SetupName "TaskSetup-Test-" + AppVersion
#else
  ; Task's own AppId. Generated once; never change it, or an upgrade installs beside the old copy.
  #define AppId "{{F152F3E1-DB93-4C68-8BB9-243A789F376C}"
  #define AppTitle "Task"
  #define FolderName "Task"
  #define DataFolderName "Task"
  #define RunValueName "Task"
  #define SetupName "TaskSetup-" + AppVersion
#endif

[Setup]
AppId={#AppId}
AppName={#AppTitle}
AppVersion={#AppVersion}
AppVerName={#AppTitle} {#AppVersion}
VersionInfoVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\{#FolderName}
; One fixed folder that holds nothing but the app, so an upgrade can replace all of it (see [InstallDelete]).
DisableDirPage=yes
UsePreviousAppDir=no
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir={#OutputDir}
OutputBaseFilename={#SetupName}
UninstallDisplayIcon={app}\Task.exe
UninstallDisplayName={#AppTitle}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupLogging=yes
; Task keeps running in the tray, so an install over a running copy has to close it first. PrepareToInstall asks it
; to quit (Task.exe --quit) and waits; Restart Manager (which also works with /SILENT) is the fallback for a copy
; that didn't, and CurStepChanged stops the install (Abort, before any file changes) if the copy is still there.
CloseApplications=force
CloseApplicationsFilter=Task.exe
RestartApplications=no

[Tasks]
; Ticked by default; an upgrade keeps the owner's earlier choice. The test build leaves it off: the app always uses
; the real data folder unless TASK_DATA_DIR is set, and a test Run value would compete with the real one for the mutex.
#ifdef TestBuild
Name: "autostart"; Description: "Start Task in the tray when I sign in"; Flags: unchecked
#else
Name: "autostart"; Description: "Start Task in the tray when I sign in"
#endif

[Files]
Source: "{#PublishDirectory}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
; The program folder is Task's alone: clear the old build first so files a newer build dropped don't linger. Only when
; an install of this AppId is registered (a fresh install must not empty some other folder's files). Not undoable: if an
; upgrade is cancelled or fails after this, the old files are gone and running setup again repairs it.
Type: filesandordirs; Name: "{app}\*"; Check: IsUpgrade

[UninstallDelete]
Type: dirifempty; Name: "{app}"

[Icons]
Name: "{userprograms}\{#AppTitle}"; Filename: "{app}\Task.exe"; WorkingDir: "{app}"

[Registry]
; Autostart. It MUST pass --background (tray only, nothing if Task already runs), see CLAUDE.md "Start-up".
; No uninsdeletevalue: it would also delete a value that starts another copy of Task (CurUninstallStepChanged checks).
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#RunValueName}"; \
  ValueData: """{app}\Task.exe"" --background"; Tasks: autostart

[Run]
Filename: "{app}\Task.exe"; Description: "Start Task now"; Flags: postinstall nowait skipifsilent
; An in-app update (/SHOWAFTERUPDATE=1) always relaunches visibly, even if Task exited before setup checked or autostart is off.
Filename: "{app}\Task.exe"; Flags: nowait skipifnotsilent; Check: ShowAfterUpdate
; A silent upgrade can't ask: put Task back (tray only) if it was running before, or if it starts at sign-in.
Filename: "{app}\Task.exe"; Parameters: "--background"; Flags: nowait skipifnotsilent; Check: StartAfterSilentInstall

[Code]
const
  // CloseTask results.
  TaskGone = 0;
  TaskElsewhere = 1;
  TaskStays = 2;
  MsgElsewhere = 'Task is running from another folder. Quit it from its tray icon, then run setup again.';
  MsgStays = 'Task is still running and would not close. Quit it from its tray icon, then run setup again.';

  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  // Task Manager's Startup tab keeps its on/off switch for each Run value here (a binary value, same name).
  RunApprovedKey = 'Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run';
  RunValue = '{#RunValueName}';

var
  WasRunning: Boolean;
  AutostartSeeded: Boolean;

function InstallDirectory(): String;
begin
  Result := ExpandConstant('{localappdata}\Programs\{#FolderName}');
end;

// True when an install of this AppId is registered: only then is the program folder Task's to replace whole.
function IsUpgrade(): Boolean;
begin
  Result := RegKeyExists(HKCU, '{#UninstallKeyFor(AppId)}');
end;

function TaskIsRunning(): Boolean;
begin
  Result := CheckForMutexes('{#InstanceMutex}');
end;

// Waits for Task to let go of its single-instance name: its clean shutdown (sync, model, store) can take seconds.
function WaitForTaskToExit(Seconds: Integer): Boolean;
var
  I: Integer;
begin
  for I := 1 to Seconds * 4 do begin
    if not TaskIsRunning() then break;
    Sleep(250);
  end;
  Result := not TaskIsRunning();
end;

// Asks the running Task to quit through its own single-instance channel, then waits (at most 30 s). The ask needs an
// installed Task.exe to run, so a Task running from another folder (first install, folder build) is reported at once.
// Inno gives no timeout for Exec, so "--quit" limits itself: it gives up after about 12 s when Task doesn't answer
// (SingleInstance.cs). An installed Task.exe from before 2026-12-15 has no such limit if Task is frozen.
// That older Task.exe asks on the old pipe name, which the older Task it belongs to listens on.
function CloseTask(AppDir: String): Integer;
var
  Code: Integer;
begin
  Result := TaskGone;
  if not TaskIsRunning() then exit;
  if not FileExists(AppDir + '\Task.exe') then begin
    Log('Task is running and there is no installed Task.exe to ask it to quit.');
    Result := TaskElsewhere;
    exit;
  end;
  if not Exec(AppDir + '\Task.exe', '--quit', '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Log('Could not run Task.exe --quit.');
  if WaitForTaskToExit(30) then Log('Task quit.')
  else begin
    Log('Task did not quit within 30 s.');
    Result := TaskStays;
  end;
end;

// Logs the reason and, when not silent, shows it.
procedure Stop(Msg: String);
begin
  Log(Msg);
  if not WizardSilent then MsgBox(Msg, mbError, MB_OK);
end;

// The uninstaller can only call "un." functions: the same ones, again.
function unTaskIsRunning(): Boolean;
begin
  Result := CheckForMutexes('{#InstanceMutex}');
end;

function unWaitForTaskToExit(Seconds: Integer): Boolean;
var
  I: Integer;
begin
  for I := 1 to Seconds * 4 do begin
    if not unTaskIsRunning() then break;
    Sleep(250);
  end;
  Result := not unTaskIsRunning();
end;

function unCloseTask(AppDir: String): Integer;
var
  Code: Integer;
begin
  Result := TaskGone;
  if not unTaskIsRunning() then exit;
  if not FileExists(AppDir + '\Task.exe') then begin
    Log('Task is running and there is no installed Task.exe to ask it to quit.');
    Result := TaskElsewhere;
    exit;
  end;
  if not Exec(AppDir + '\Task.exe', '--quit', '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Log('Could not run Task.exe --quit.');
  if unWaitForTaskToExit(30) then Log('Task quit.')
  else begin
    Log('Task did not quit within 30 s.');
    Result := TaskStays;
  end;
end;

procedure unStop(Msg: String);
begin
  Log(Msg);
  if not UninstallSilent then MsgBox(Msg, mbError, MB_OK);
end;

// An older setup must not replace a newer build: its database may be newer too. /ALLOWDOWNGRADE=1 overrides.
function InitializeSetup(): Boolean;
var
  Installed, Msg: String;
  InstalledVersion, SetupVersion: Int64;
begin
  Result := True;
  if ExpandConstant('{param:ALLOWDOWNGRADE|0}') = '1' then exit;
  if RegQueryStringValue(HKCU, '{#UninstallKeyFor(AppId)}', 'DisplayVersion', Installed) and
     StrToVersion(Installed, InstalledVersion) and StrToVersion('{#AppVersion}', SetupVersion) and
     (ComparePackedVersion(InstalledVersion, SetupVersion) > 0) then begin
    Msg := 'Task ' + Installed + ' is installed; this setup is {#AppVersion}, older. Setup will not replace a newer ' +
      'build (its data may be newer too). To do it anyway, run setup with /ALLOWDOWNGRADE=1.';
    Stop(Msg);
    Result := False;
  end;
end;

// True when the Run value starts the Task.exe in AppDir. Settings has the same switch, so the Run value, not the
// remembered checkbox, says whether Task starts at sign-in. (The uninstaller needs its own copy: "un".)
function RunValueStartsApp(AppDir: String): Boolean;
var
  Command: String;
begin
  Result := RegQueryStringValue(HKCU, RunKey, RunValue, Command)
    and (Pos(Lowercase(AddBackslash(AppDir)), Lowercase(Command)) > 0);
end;

function unRunValueStartsApp(AppDir: String): Boolean;
var
  Command: String;
begin
  Result := RegQueryStringValue(HKCU, RunKey, RunValue, Command)
    and (Pos(Lowercase(AddBackslash(AppDir)), Lowercase(Command)) > 0);
end;

// On an upgrade Inno ticks the box from the last setup, which ignores a later change in Settings: start from what is
// really set (a Run value for another folder counts as off). Once, so the owner's own choice on the page stands.
procedure SeedAutostartFromRunValue();
begin
  if AutostartSeeded or not IsUpgrade() then exit;
  AutostartSeeded := True;
  if RunValueStartsApp(InstallDirectory()) then WizardSelectTasks('autostart')
  else WizardSelectTasks('!autostart');
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = wpSelectTasks then SeedAutostartFromRunValue();
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if WizardSilent then SeedAutostartFromRunValue();  // no page to seed it on
  // The folder is wiped on every upgrade, so it can't be anywhere else (/DIR=... on the command line).
  if CompareText(RemoveBackslashUnlessRoot(WizardDirValue), InstallDirectory()) <> 0 then begin
    Result := 'Task installs only into ' + InstallDirectory() + '.';
    exit;
  end;
  WasRunning := TaskIsRunning();
  Log('Task running before install: ' + IntToStr(Ord(WasRunning)));
  // A copy that stays is left to CloseApplications=force (Restart Manager), then to CurStepChanged below.
  if CloseTask(InstallDirectory()) = TaskElsewhere then Result := MsgElsewhere;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then begin
    // Restart Manager has had its turn by now. A copy that is still running holds files open: stop, nothing changed yet.
    if not WaitForTaskToExit(10) then begin
      Stop(MsgStays);
      Abort;
    end;
  end;
  // A task left unticked on an upgrade: Inno doesn't remove what an earlier install wrote. Only our own entry: a value
  // that starts another copy of Task is not ours to delete.
  if (CurStep = ssPostInstall) and not WizardIsTaskSelected('autostart') and RunValueStartsApp(InstallDirectory()) then
    RegDeleteValue(HKCU, RunKey, RunValue);
end;

function ShowAfterUpdate(): Boolean;
begin
  Result := ExpandConstant('{param:SHOWAFTERUPDATE|0}') = '1';
end;

function StartAfterSilentInstall(): Boolean;
begin
  Result := not ShowAfterUpdate() and (WasRunning or WizardIsTaskSelected('autostart'));
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
  Delete: Boolean;
begin
  if CurUninstallStep = usUninstall then begin
    // After the "Are you sure?" box (answering No never closes Task), before anything is removed.
    case unCloseTask(ExpandConstant('{app}')) of
      TaskElsewhere: begin unStop(MsgElsewhere); Abort; end;
      TaskStays: begin unStop(MsgStays); Abort; end;
    end;
    // The box or the Settings switch wrote this value: remove it, or a dead start-up item stays. Only when it starts
    // this install's Task.exe: an entry for another copy of Task is not ours to delete.
    if unRunValueStartsApp(ExpandConstant('{app}')) then begin
      RegDeleteValue(HKCU, RunKey, RunValue);
      RegDeleteValue(HKCU, RunApprovedKey, RunValue);
    end;
    exit;
  end;
  if CurUninstallStep <> usPostUninstall then exit;
  DataDir := ExpandConstant('{localappdata}\{#DataFolderName}');
  if not DirExists(DataDir) then exit;
  // The owner's tasks, settings and model live here. Kept unless asked for: /DELETEDATA=1, or Yes in the box (the
  // box is not shown in a silent uninstall, and its default is No).
  Delete := ExpandConstant('{param:DELETEDATA|0}') = '1';
  if not Delete and not UninstallSilent then
    Delete := MsgBox('Also delete your Task data?'#13#10#13#10 + DataDir + #13#10#13#10 +
      'This removes your tasks, settings and the model. Choose No to keep them.',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
  if Delete then DelTree(DataDir, True, True, True);
end;
