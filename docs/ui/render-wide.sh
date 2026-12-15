#!/bin/sh
# Render the wide-mode mocks (wide.html) in light and dark to wide-<screen>-<theme>.png next to this file (headless Chrome, 1x).
# Usage: docs/ui/render-wide.sh [name...]   (no names: every one). Runs on a Mac and in Git Bash on Windows; CHROME=... to override.
set -e
cd "$(dirname "$0")"
if [ -z "$CHROME" ]; then
  for c in "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome" "/c/Program Files/Google/Chrome/Application/chrome.exe"; do
    [ -x "$c" ] && CHROME="$c" && break
  done
fi
[ -n "$CHROME" ] || { echo "Chrome not found: set CHROME" >&2; exit 1; }
HERE="$(pwd -W 2>/dev/null || pwd)" # Git Bash: Chrome wants a drive path
PROFILE="$(mktemp -d)"
trap 'rm -rf "$PROFILE"' EXIT
# name:screen:size. 1280x672 is the laptop: 1920x1080 at 150 % is 1280x720, less the taskbar.
for shot in now:now:1280,800 triage:triage:1280,800 alltasks:alltasks:1280,800 waiting:waiting:1280,800 week:week:1280,800 \
            weeksections:weeksections:1280,800 plan:plan:1280,800 copilot:copilot:1280,800 \
            alltasks1920:alltasks:1920,1080 alltasks920:alltasks:920,800 alltaskslaptop:alltasks:1280,672 $EXTRA; do
  name=${shot%%:*}; rest=${shot#*:}; screen=${rest%%:*}; size=${rest#*:}
  [ $# -eq 0 ] || case " $* " in *" $name "*) ;; *) continue ;; esac
  for theme in light dark; do
    "$CHROME" --headless=new --disable-gpu --hide-scrollbars --allow-file-access-from-files \
      --force-device-scale-factor=1 --virtual-time-budget=3000 --user-data-dir="$PROFILE" \
      --window-size=$size --screenshot="$HERE/wide-$name-$theme.png" "file:///${HERE#/}/wide.html#$screen-$theme" >/dev/null 2>&1
  done
done
