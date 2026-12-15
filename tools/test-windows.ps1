# Windows tests. See docs\WINDOWS-TEST-PLAN.md. Tiers built so far: 1 (build and unit tests), 2 (UI), 3 (-Model).
#   powershell -ExecutionPolicy Bypass -File tools\test-windows.ps1 -Quick   # tier 1 only
#   powershell -ExecutionPolicy Bypass -File tools\test-windows.ps1          # also publish and run the UI tests
#   powershell -ExecutionPolicy Bypass -File tools\test-windows.ps1 -Model   # also the real models (needs the files, see -Model below)
# -Model needs the Qwen and Whisper files once (the plan names them). It looks in $env:TASK_MODEL_PATH / $env:TASK_SPEECH_MODEL_PATH,
# then $env:TASK_MODELS_DIR, %LOCALAPPDATA%\Task\models and %LOCALAPPDATA%\Drop\Models\Speech, and uses a file only if its
# size and SHA-256 are the pinned ones. A missing file fails the tier and says what to download; nothing is ever downloaded.
# Results go to artifacts\test-windows\. Exits non-zero on any failure. Works in Windows PowerShell 5.1.
param(
    [switch]$Quick,
    [switch]$Model,
    [switch]$Cpu,
    [switch]$Outlook,
    [switch]$Force # -Model: go on although ExtractionBench or a TASK_BUSY_PROCESSES process runs
)

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$root = Split-Path -Parent $PSScriptRoot
$solution = Join-Path $root 'TaskApp.sln'
$results = Join-Path $root 'artifacts\test-windows'
if (Test-Path $results) { Remove-Item -Recurse -Force $results -ErrorAction Stop }
New-Item -ItemType Directory -Force $results -ErrorAction Stop | Out-Null

if (-not $Quick) {
    Write-Warning ('The UI tests take over the keyboard and mouse for a few minutes: hands off until the summary. ' +
        'Quit Task first. A failed test saves a screenshot of the whole screen, so close anything private.')
}
if ($Cpu) { Write-Host '-Cpu: not built yet (the app has no switch to turn the GPU off).' }
if ($Outlook) { Write-Host '-Outlook: not built yet.' }

# The model files of the -Model tier: name, size and SHA-256 as in ModelCatalog.Default / SpeechModelCatalog.Default.
$modelSpecs = @(
    @{ Var = 'TASK_MODEL_PATH'; Names = @('Qwen3-4B-Instruct-2507-Q4_K_M.gguf', 'Qwen3-4B-Instruct-2507-Q4_K_M.3605803b982c.gguf')
       Size = 2497281120; Sha = '3605803b982cb64aead44f6c1b2ae36e3acdb41d8e46c8a94c6533bc4c67e597'
       Url = 'https://huggingface.co/unsloth/Qwen3-4B-Instruct-2507-GGUF/resolve/a06e946bb6b655725eafa393f4a9745d460374c9/Qwen3-4B-Instruct-2507-Q4_K_M.gguf' },
    @{ Var = 'TASK_SPEECH_MODEL_PATH'; Names = @('ggml-small.en.bin', 'ggml-small.en.c6138d6d58ec.bin')
       Size = 487614201; Sha = 'c6138d6d58ecc8322097e0f987c32f1be8bb0a18532a3f88f734d1bbf9c41e5d'
       Url = 'https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-small.en.bin' }
)
function Find-ModelFile($spec) {
    $dirs = @($env:TASK_MODELS_DIR, (Join-Path $env:LOCALAPPDATA 'Task\models'), (Join-Path $env:LOCALAPPDATA 'Drop\Models\Speech')) |
        Where-Object { $_ }
    $candidates = @([Environment]::GetEnvironmentVariable($spec.Var)) +
        @(foreach ($dir in $dirs) { foreach ($name in $spec.Names) { Join-Path $dir $name } })
    foreach ($path in $candidates | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) }) {
        if ((Get-Item -LiteralPath $path).Length -ne $spec.Size) { continue }
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -eq $spec.Sha) { return $path }
    }
    return $null
}
$modelNotes = @() # what the -Model tier couldn't use
$modelPaths = @{}
if ($Model) {
    foreach ($spec in $modelSpecs) {
        $found = Find-ModelFile $spec
        # Set only for the model tier (below): the tests that read these variables are slow and must not run in tier 1.
        $modelPaths[$spec.Var] = $found
        [Environment]::SetEnvironmentVariable($spec.Var, $null)
        if (-not $found) {
            $modelNotes += "model file missing: $($spec.Names[0]) ($([math]::Round($spec.Size / 1e6)) MB). Download $($spec.Url) and put it in %LOCALAPPDATA%\Task\models, or set $($spec.Var) (or TASK_MODELS_DIR) to it."
        }
    }
    $modelNotes | ForEach-Object { Write-Warning $_ }
    # The model tier loads 2.5 GB onto the GPU and needs a quiet desktop: fail before building, unless -Force.
    # Which other processes must not run (a game with strict anti-cheat, say) is the owner's list, not the repo's:
    # TASK_BUSY_PROCESSES, comma separated, or '-' for none. Unset means we don't know, so fail closed.
    # A shell started before the variable was set doesn't see it, so fall back to the user's stored value (read only).
    $busyEnv = $env:TASK_BUSY_PROCESSES
    if (-not $busyEnv) { $busyEnv = [Environment]::GetEnvironmentVariable('TASK_BUSY_PROCESSES', 'User') }
    $busyEnv = if ($busyEnv) { $busyEnv.Trim() } else { '' }
    if (-not $busyEnv -and -not $Force) {
        Write-Host "FAIL: set TASK_BUSY_PROCESSES to a comma list of processes that must not be running, or '-' for none (or pass -Force)."
        exit 1
    }
    $extraBusy = @($busyEnv -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ -and $_ -ne '-' })
    $busy = @('ExtractionBench') + $extraBusy | Where-Object { Get-Process -Name $_ -ErrorAction SilentlyContinue }
    if ($busy -and -not $Force) {
        Write-Host "FAIL: $($busy -join ' and ') is running. It uses the GPU or the desktop, so the model tier may fail or give wrong timings. Close it and run again, or pass -Force."
        exit 1
    }
    if ($busy) { Write-Warning "$($busy -join ' and ') is running; going on because of -Force." }
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Host 'FAIL: dotnet not found. Install the .NET 10 SDK (version in global.json).'
    exit 1
}

# Tests use their own data folder, never the real tasks. In TEMP: the repo may be somewhere synced.
$previousDataDir = $env:TASK_DATA_DIR
$previousUiExe = $env:TASK_UI_EXE
$env:TASK_UI_EXE = $null
$dataDir = Join-Path $env:TEMP ('task-tests-' + [guid]::NewGuid().ToString('N'))
$env:TASK_DATA_DIR = $dataDir
$failed = $false
Push-Location $root
try {
    dotnet build $solution | Tee-Object -FilePath (Join-Path $results 'build.log')
    if ($LASTEXITCODE -ne 0) {
        Write-Host "FAIL: build. See $results\build.log"
        exit 1
    }

    dotnet test $solution --no-build --filter 'Tier!=UI&Tier!=Slow' --logger "trx;LogFilePrefix=tw" --results-directory $results |
        Tee-Object -FilePath (Join-Path $results 'test.log')
    if ($LASTEXITCODE -ne 0) { $failed = $true }

    # Tier 2: the UI tests drive the published build. $uiProblem says why they didn't run.
    $uiProblem = $null
    if (-not $Quick) {
        if (Get-Process -Name Task -ErrorAction SilentlyContinue) {
            $uiProblem = 'Task is running. Quit it from the tray, then run again.'
        }
        else {
            try {
                & (Join-Path $PSScriptRoot 'publish.ps1') | Tee-Object -FilePath (Join-Path $results 'publish.log')
                if ($LASTEXITCODE -ne 0) { $uiProblem = "publish failed. See $results\publish.log" }
            }
            catch { $uiProblem = "publish failed: $_" }
        }
        if (-not $uiProblem) {
            $env:TASK_UI_EXE = Join-Path $root 'artifacts\publish\TaskApp-win-x64\Task.exe'
            dotnet test (Join-Path $root 'tests\TaskApp.UiTests') --filter 'Tier=UI' `
                --logger "trx;LogFilePrefix=ui" --results-directory $results |
                Tee-Object -FilePath (Join-Path $results 'ui-test.log')
            if ($LASTEXITCODE -ne 0) { $failed = $true }
        }
    }

    # Tier 3: the real models (ModelDownloadServerTests are cheap and run in tier 1). Their tests are in three projects; each run gets its own .trx prefix ("model-").
    if ($Model) {
        foreach ($var in $modelPaths.Keys) { [Environment]::SetEnvironmentVariable($var, $modelPaths[$var]) }
        if (-not $Quick -and -not $uiProblem) {
            dotnet test (Join-Path $root 'tests\TaskApp.UiTests') --no-build --filter 'Tier=Slow' `
                --logger "trx;LogFilePrefix=model-ui" --results-directory $results |
                Tee-Object -FilePath (Join-Path $results 'model-ui-test.log')
            if ($LASTEXITCODE -ne 0) { $failed = $true }
        }
        dotnet test (Join-Path $root 'tests\TaskApp.Extraction.Tests') --no-build `
            --filter 'FullyQualifiedName~ModelEvalTests' --logger "trx;LogFilePrefix=model-ext" --results-directory $results |
            Tee-Object -FilePath (Join-Path $results 'model-ext-test.log')
        if ($LASTEXITCODE -ne 0) { $failed = $true }
        dotnet test (Join-Path $root 'tests\TaskApp.Speech.Tests') --no-build `
            --filter 'FullyQualifiedName~WhisperSpeechRecognizerTests' --logger "trx;LogFilePrefix=model-speech" --results-directory $results |
            Tee-Object -FilePath (Join-Path $results 'model-speech-test.log')
        if ($LASTEXITCODE -ne 0) { $failed = $true }
    }
}
finally {
    $env:TASK_DATA_DIR = $previousDataDir
    $env:TASK_UI_EXE = $previousUiExe
    if (Test-Path $dataDir) { Remove-Item -Recurse -Force $dataDir -ErrorAction SilentlyContinue }
    # UI test data folders that were still locked when their test ended.
    Get-ChildItem -Path ([System.IO.Path]::GetTempPath()) -Directory -Filter 'task-ui-*' -ErrorAction SilentlyContinue |
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    Pop-Location
}

# One line per test project, read from the .trx files. A project with no results (crashed, not built) fails.
# UiFactAttribute.NoBuildMarker in tests\TaskApp.UiTests\UiFact.cs: keep the two in step.
$noBuildMarker = '[ui-exe-missing]'
$modelMissingMarker = '[model-missing]' # ModelFiles.ModelMissing in tests\TaskApp.UiTests\ModelFiles.cs
$counts = @{}
$unplannedSkips = @{} # per project: skipped tests whose reason isn't a deliberate [Fact(Skip = "...")]
foreach ($file in Get-ChildItem -Path $results -Filter *.trx) {
    [xml]$trx = Get-Content -Raw -LiteralPath $file.FullName
    $first = @($trx.TestRun.TestDefinitions.UnitTest)[0]
    if ($null -eq $first) { continue }
    $name = [System.IO.Path]::GetFileNameWithoutExtension($first.storage)
    if ($file.Name.StartsWith('model-')) { $name += ' [model]' }
    $counts[$name] = $trx.TestRun.ResultSummary.Counters
    # xUnit writes the skip reason to ErrorInfo. UiFact starts it with $noBuildMarker when the run has no published
    # build: that skip, or one with no reason, means nothing was proved.
    $unplannedSkips[$name] = @(@($trx.TestRun.Results.UnitTestResult) | Where-Object {
        $_.outcome -eq 'NotExecuted' -and (
            [string]::IsNullOrWhiteSpace($_.Output.ErrorInfo.Message) -or $_.Output.ErrorInfo.Message.StartsWith($noBuildMarker) -or
            $_.Output.ErrorInfo.Message.StartsWith($modelMissingMarker))
    }).Count
}

$summary = @()
foreach ($project in Get-ChildItem -Path (Join-Path $root 'tests') -Recurse -Filter *.csproj | Sort-Object BaseName) {
    $isUi = $project.BaseName -eq 'TaskApp.UiTests'
    if ($isUi -and $Quick) { continue }
    if ($isUi -and $uiProblem) {
        $summary += "FAIL  $($project.BaseName): $uiProblem"
        $failed = $true
        continue
    }
    $c = $counts[$project.BaseName]
    if ($null -eq $c) {
        $summary += "FAIL  $($project.BaseName): no results"
        $failed = $true
        continue
    }
    $bad = [int]$c.failed + [int]$c.error + [int]$c.timeout + [int]$c.aborted
    $skipped = [int]$c.total - [int]$c.executed
    $verdict = 'PASS'
    $note = ''
    # A UI test skipped for want of a build (or none run at all) means the run proved nothing. A test skipped on
    # purpose with [Fact(Skip = "reason")] is only counted.
    if ($isUi -and [int]$c.executed -eq 0) { $note = ' (no UI test ran)' }
    elseif ($isUi -and $unplannedSkips[$project.BaseName] -gt 0) { $note = " ($($unplannedSkips[$project.BaseName]) not run: no build)" }
    if ($bad -gt 0 -or $note) { $verdict = 'FAIL'; $failed = $true }
    $summary += "$verdict  $($project.BaseName): $($c.passed) passed, $bad failed, $skipped skipped$note"
}
# The model tier: one line per project that ran model tests. Nothing run (the model file is missing, so every test skipped)
# or a test skipped for a missing file proves nothing, so it fails.
foreach ($key in $counts.Keys | Where-Object { $_.EndsWith(' [model]') } | Sort-Object) {
    $c = $counts[$key]
    $bad = [int]$c.failed + [int]$c.error + [int]$c.timeout + [int]$c.aborted
    $skipped = [int]$c.total - [int]$c.executed
    $note = ''
    if ([int]$c.executed -eq 0) { $note = ' (nothing ran: model file missing?)' }
    elseif ($unplannedSkips[$key] -gt 0) { $note = " ($($unplannedSkips[$key]) not run: model file missing)" }
    $verdict = 'PASS'
    if ($bad -gt 0 -or $note) { $verdict = 'FAIL'; $failed = $true }
    $base = $key -replace ' \[model\]$', ''
    $label = @(Get-ChildItem -Path (Join-Path $root 'tests') -Recurse -Filter *.csproj | Where-Object { $_.BaseName -ieq $base })[0].BaseName + ' [model]'
    $summary += "$verdict  ${label}: $($c.passed) passed, $bad failed, $skipped skipped$note"
}
if ($Model -and $Quick) { $summary += 'NOTE  -Quick with -Model: the UI model tests (real mail and voice) did not run.' }
$modelNotes | ForEach-Object { $summary += "NOTE  $_" }
if ($modelNotes.Count -gt 0) { $failed = $true }
if ($failed) { $summary += 'FAILED' } else { $summary += 'ALL PASSED' }

Write-Host ''
$summary | ForEach-Object { Write-Host $_ }
$summary | Set-Content -Path (Join-Path $results 'summary.txt')
Write-Host "Results: $results"
$evidence = @(Get-ChildItem -Path $results -Directory |
    Where-Object { Test-Path (Join-Path $_.FullName 'screen.png') })
if ($evidence.Count -gt 0) {
    Write-Host 'Screenshot and app.log of each failed UI test:'
    $evidence | ForEach-Object { Write-Host "  $($_.FullName)" }
}
if ($failed) { exit 1 }
exit 0
