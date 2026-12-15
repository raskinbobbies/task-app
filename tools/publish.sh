#!/usr/bin/env bash
# Self-contained win-x64 folder publish of the WPF app (cross-publish works on the Mac with the official SDK in
# ~/.dotnet; EnableWindowsTargeting is set in Directory.Build.props). Output: artifacts/publish/TaskApp-win-x64/.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
out="$root/artifacts/publish/TaskApp-win-x64"
export PATH="$HOME/.dotnet:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1
rm -rf "$out"
dotnet publish "$root/src/TaskApp.App/TaskApp.App.csproj" -p:PublishProfile=win-x64 -o "$out" "$@"
cp "$root/tools/preflight.ps1" "$out/"
echo "Published to $out"
echo "Size: $(du -sh "$out" | cut -f1) ($(find "$out" -type f | wc -l | tr -d ' ') files)"
