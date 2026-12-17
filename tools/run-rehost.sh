#!/usr/bin/env bash
# Runs the re-hosted player built by 'bonkport rehost' (work/rehost/player): the game's own player binaries and
# data, with the translated code on a natively compiled IL2CPP runtime. Every run writes a census of the native <->
# translated crossings next to its log.
#
# usage: tools/run-rehost.sh [--ios] [player args...]      e.g. -screen-fullscreen 0
#
#   (default)  Your real home folder: the game finds Steam and your saves. The saves are backed up first; Steam Cloud
#              can sync saves on exit, so use Steam offline mode for tests.
#   --ios      Simulates the iOS build: libraries iOS does not have (Steam, libudev, SDL2) are stubbed, and any call
#              between translated and native code without a typed bridge stops the game with a diagnostic
#              (BONK_STRICT). Runs with a separate home folder (work/rehost/ios-home), so your saves and settings
#              are never touched; progress made there stays there.
set -eu
repo=$(cd "$(dirname "$0")/.." && pwd)
work=${BONK_WORK:-$repo/work}
player=$work/rehost/player
[ -f "$player/GameAssembly.so" ] || { echo "missing $player/GameAssembly.so; run 'bonkport rehost' first" >&2; exit 2; }

ios=0
if [ "${1:-}" = "--ios" ]; then ios=1; shift; fi

data=$(find "$player" -maxdepth 1 -name '*_Data' | head -n1)
exe=$(find "$player" -maxdepth 1 -type f -name '*.x86_64' | head -n1)
[ -n "$data" ] && [ -n "$exe" ] || { echo "no *_Data / *.x86_64 in $player" >&2; exit 2; }
stamp=$(date +%Y%m%d-%H%M%S)
log=$work/rehost/run-$stamp.log
export BONK_LB_CENSUS=$work/rehost/census-$stamp.tsv

if [ $ios = 1 ]; then
  home=$work/rehost/ios-home
  mkdir -p "$home"
  export HOME=$home XDG_CONFIG_HOME=$home/.config XDG_DATA_HOME=$home/.local/share XDG_CACHE_HOME=$home/.cache
  export BONK_STRICT=1 BONK_IOS_SHIMS=1
  echo "iOS simulation: home $home, strict bridges, desktop libraries stubbed"
else
  company=$(sed -n 1p "$data/app.info"); product=$(sed -n 2p "$data/app.info")
  saves="$HOME/.config/unity3d/$company/$product"
  if [ -d "$saves" ]; then
    mkdir -p "$work/save-backups"
    tar -C "$(dirname "$saves")" -czf "$work/save-backups/$product-$stamp.tgz" "$(basename "$saves")"
    echo "backed up $saves -> $work/save-backups/$product-$stamp.tgz"
  fi
fi
echo "log: $log"
cd "$player"
"$exe" -logFile - "$@" 2>&1 | tee "$log"
