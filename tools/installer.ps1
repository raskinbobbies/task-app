# Builds the per-user setup file: publish (tools\publish.ps1), then Inno Setup on installer\Task.iss.
# Output: artifacts\installer\TaskSetup-<version>.exe. The version comes from src\TaskApp.App\TaskApp.App.csproj.
#   powershell -ExecutionPolicy Bypass -File tools\installer.ps1
#   -SkipPublish  reuse the folder build already in artifacts\publish\TaskApp-win-x64
#   -TestBuild    names every AppId, folder and Run value for a throwaway install (TaskSetup-Test-<version>.exe)
# Needs Inno Setup 6 or 7 (ISCC.exe). Per-user is enough: winget install JRSoftware.InnoSetup --scope user,
# or set INNO_SETUP to the folder that holds ISCC.exe. Makes no network call.
param([switch]$SkipPublish, [switch]$TestBuild, [string]$InformationalVersion = '')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$publish = Join-Path $root 'artifacts\publish\TaskApp-win-x64'
$outDir = Join-Path $root 'artifacts\installer'

$csproj = [xml](Get-Content -Raw (Join-Path $root 'src\TaskApp.App\TaskApp.App.csproj'))
$version = ($csproj.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "TaskApp.App.csproj needs <Version>major.minor.patch</Version>, found '$version'." }

$candidates = @(
    $(if ($env:INNO_SETUP) { Join-Path $env:INNO_SETUP 'ISCC.exe' }),
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 7\ISCC.exe'),
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 7\ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 7\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe')
) | Where-Object { $_ -and (Test-Path $_) }
$iscc = $candidates | Select-Object -First 1
if (-not $iscc) { throw 'ISCC.exe not found. Install Inno Setup per user (winget install JRSoftware.InnoSetup --scope user) or set INNO_SETUP.' }

if (-not $SkipPublish) {
    $publishArgs = @()
    if ($InformationalVersion) { $publishArgs += "-p:InformationalVersion=$InformationalVersion" }
    & (Join-Path $PSScriptRoot 'publish.ps1') @publishArgs
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
if (-not (Test-Path (Join-Path $publish 'Task.exe'))) { throw "No folder build at $publish (run without -SkipPublish)." }

New-Item -ItemType Directory -Force $outDir | Out-Null
$defines = @("/DPublishDirectory=$publish", "/DOutputDir=$outDir", "/DAppVersion=$version")
if ($TestBuild) { $defines += '/DTestBuild' }
& $iscc @defines (Join-Path $root 'installer\Task.iss')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$name = if ($TestBuild) { "TaskSetup-Test-$version.exe" } else { "TaskSetup-$version.exe" }
$setup = Join-Path $outDir $name
$mb = [math]::Round((Get-Item $setup).Length / 1MB, 1)
Write-Host "Setup file: $setup ($mb MB)"
