#!/bin/sh
# Re-render every mock screen in light and dark to the PNGs next to this file (headless Chrome, 1x, real size).
# Usage: docs/ui/render.sh [screen...]   (no names: every screen; CHROME=/path/to/chrome to override). Mock renders, not WPF captures.
set -e
cd "$(dirname "$0")"
CHROME="${CHROME:-/Applications/Google Chrome.app/Contents/MacOS/Google Chrome}"
# Git Bash on Windows: Chrome wants a drive path in the file URL (CHROME="/c/Program Files/Google/Chrome/Application/chrome.exe").
HERE="$(pwd -W 2>/dev/null || pwd)"
PROFILE="$(mktemp -d)"
trap 'rm -rf "$PROFILE"' EXIT
for screen in contacts contact contacttasks contactshared duplicates mergeconfirm mergeowner mergeundo mergeundolong mergeundofail contactother split deleteconfirm alltasks allreply detail detailempty detailbackfill allmenu allcontact allsearch allsearchempty allhistory now nowreply nowmail nowmailerror allmail allmailerror note noteopen notelong nowempty empty alldone snoozed undo loaderror banner quickwins error focus keepgoing menu nowmenu calendar \
              triage triagepreview triagepreviewoff triagereply triagecapture triagemailerror triagepaused triagedone triageerror triageempty \
              eodconfirm eod eodmore eodzero eoderror week weekempty weekmore weekearlier weekerror capture captureempty captureerror capturemenu settings settingssigninother settingssigninerror settingsshortcuts settingsyou settingsdata settingsfolders settingsfolderscut settingsfoldersclosed settingsfoldersoff settingskeys settingserror settingserrorkeys settingssave settingsmore settingsexport settingsolder settingsolderrun settingsolderdone settingsolderoff settingsoldermodel settingsmodelmissing settingsmodelrun settingsmodelfail export exporterror memory memoryempty memorymenu memoryreset memorynotice traymenu traymenupaused trayicons stillclosing \
              meeting meetingtyping meetingrec meetingtx meetingdl meetingneedsmodel meetingerror \
              plan plannocal planwont planmany planfull planover plancopilot plancopied planprep planprepcopied \
              status statusguard statusnew statuspaused statuswaiting statusskipped statusretrying statuscut statusqueue statusreading statusolder statusolderend statusmodelwait statusreadingmenu statusmailpaused statusmailpausedhand nowmenupaused \
              nowwaiting nowwaitingreply allwaiting allwaitingundo settingswaiting settingswaitingaddress \
              contactwaiting contactwaitingundo allwaitingcontact allwaitingsearch allwaitingmenu \
              copilot copilotcopied copilotempty copilotsummary copilotsame copilotlike copilotask copilotplain copilotunreadable copilotunreadableopen copilotnotes copiloterror copilotloaderror copilotdone copilotmenu settingshosts \
              askclosed ask askdone askwaiting askunread askadded; do
  [ $# -eq 0 ] || case " $* " in *" $screen "*) ;; *) continue ;; esac
  case $screen in
    capture*) size=552,330 ;;
    meeting*) size=552,300 ;;
    settings*|contact*|memory*|duplicates|merge*|split|deleteconfirm) size=480,680 ;;
    export*) size=440,400 ;;
    ask|askdone|askwaiting|askunread|askadded) size=440,820 ;;
    traymenu|traymenupaused) size=300,440 ;;
    trayicons) size=300,330 ;;
    stillclosing) size=380,200 ;;
    *) size=440,600 ;;
  esac
  for theme in light dark; do
    "$CHROME" --headless=new --disable-gpu --hide-scrollbars --allow-file-access-from-files \
      --force-device-scale-factor=1 --virtual-time-budget=3000 --user-data-dir="$PROFILE" \
      --window-size=$size --screenshot="$HERE/$screen-$theme.png" "file:///${HERE#/}/mock.html#$screen-$theme" >/dev/null 2>&1
  done
done
