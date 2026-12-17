#!/usr/bin/env bash
# Runs a Unity IL2CPP Linux player with the translated code injected (work/loopback/libbonk_loopback.so).
# Backs up the game's local save folder first. Steam Cloud can sync saves on exit, so for early tests consider
# setting Steam to offline mode or turning off Steam Cloud for the game.
#
# usage: tools/run-loopback.sh <game dir> [player args...]      e.g. -batchmode -nographics, -screen-fullscreen 0
set -eu
game=${1:?usage: run-loopback.sh <game dir> [player args...]}
shift
repo=$(cd "$(dirname "$0")/.." && pwd)
work=${BONK_WORK:-$repo/work}
lib=$work/loopback/libbonk_loopback.so
[ -f "$lib" ] || { echo "missing $lib; run 'bonkport loopback' first" >&2; exit 2; }

data=$(find "$game" -maxdepth 1 -type d -name '*_Data' | head -n1)
exe=$(find "$game" -maxdepth 1 -type f -name '*.x86_64' | head -n1)
[ -n "$data" ] && [ -n "$exe" ] || { echo "no *_Data / *.x86_64 in $game" >&2; exit 2; }
company=$(sed -n 1p "$data/app.info"); product=$(sed -n 2p "$data/app.info")
saves="$HOME/.config/unity3d/$company/$product"
stamp=$(date +%Y%m%d-%H%M%S)
if [ -d "$saves" ]; then
  mkdir -p "$work/save-backups"
  tar -C "$(dirname "$saves")" -czf "$work/save-backups/$product-$stamp.tgz" "$(basename "$saves")"
  echo "backed up $saves -> $work/save-backups/$product-$stamp.tgz"
fi
log=$work/loopback/run-$stamp.log
echo "log: $log"
cd "$game"
BONK_LB_VERBOSE=${BONK_LB_VERBOSE:-1} LD_PRELOAD="$lib" "$exe" -logFile - "$@" 2>&1 | tee "$log"
