# Self-contained win-x64 folder publish of the WPF app. Output: artifacts\publish\TaskApp-win-x64\.
# Runs on the laptop without an installed .NET runtime; copy the whole folder (e.g. to %LOCALAPPDATA%\Programs\Task).
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'artifacts\publish\TaskApp-win-x64'
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
dotnet publish (Join-Path $root 'src\TaskApp.App\TaskApp.App.csproj') -p:PublishProfile=win-x64 -o $out @args
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$runtimesDir = Join-Path $out 'runtimes'
if (Test-Path $runtimesDir) {
    Get-ChildItem -Path $runtimesDir -Directory |
        Where-Object { $_.Name -ne 'win-x64' } |
        Remove-Item -Recurse -Force
}
$metalShader = Join-Path $out 'ggml-metal.metal'
if (Test-Path $metalShader) { Remove-Item -Force $metalShader }

Copy-Item (Join-Path $PSScriptRoot 'preflight.ps1') $out
$files = Get-ChildItem -Recurse -File $out
$mb = [math]::Round(($files | Measure-Object -Sum Length).Sum / 1MB, 1)
Write-Host "Published to $out"
Write-Host "Size: $mb MB ($($files.Count) files)"
