#!/usr/bin/env bash
# Runs the re-hosted player built by 'bonkport rehost' (work/rehost/player): the game's own player binaries and
# data, with the translated code on a natively compiled IL2CPP runtime. Backs up the game's save folder first;
# Steam Cloud can sync saves on exit, so use Steam offline mode for tests.
#
# usage: tools/run-rehost.sh [player args...]      e.g. -batchmode -nographics, -screen-fullscreen 0
set -eu
repo=$(cd "$(dirname "$0")/.." && pwd)
work=${BONK_WORK:-$repo/work}
player=$work/rehost/player
[ -f "$player/GameAssembly.so" ] || { echo "missing $player/GameAssembly.so; run 'bonkport rehost' first" >&2; exit 2; }

data=$(find "$player" -maxdepth 1 -name '*_Data' | head -n1)
exe=$(find "$player" -maxdepth 1 -type f -name '*.x86_64' | head -n1)
[ -n "$data" ] && [ -n "$exe" ] || { echo "no *_Data / *.x86_64 in $player" >&2; exit 2; }
company=$(sed -n 1p "$data/app.info"); product=$(sed -n 2p "$data/app.info")
saves="$HOME/.config/unity3d/$company/$product"
stamp=$(date +%Y%m%d-%H%M%S)
if [ -d "$saves" ]; then
  mkdir -p "$work/save-backups"
  tar -C "$(dirname "$saves")" -czf "$work/save-backups/$product-$stamp.tgz" "$(basename "$saves")"
  echo "backed up $saves -> $work/save-backups/$product-$stamp.tgz"
fi
log=$work/rehost/run-$stamp.log
echo "log: $log"
cd "$player"
"$exe" -logFile - "$@" 2>&1 | tee "$log"
