#!/usr/bin/env bash
# Symbolizes the crash backtrace bonk writes to player.log on iOS ("[bonk]   +0x..." lines are offsets from the
# executable's load address). The log names the executable's UUID; each 'bonkport ios' build keeps its executable
# under <work>/ios/symbols/<UUID>, so pass that folder (or the executable itself).
#
# usage: tools/symbolize-ios-log.sh <player.log> <symbols folder | executable>
set -eu
log=${1:?usage: symbolize-ios-log.sh <player.log> <symbols folder | executable>}
exe=${2:?usage: symbolize-ios-log.sh <player.log> <symbols folder | executable>}
if [ -d "$exe" ]; then
  uuid=$(grep -oE 'executable uuid [0-9A-F-]{36}' "$log" | head -n1 | awk '{print $3}')
  [ -n "$uuid" ] || { echo "the log names no executable uuid" >&2; exit 2; }
  [ -f "$exe/$uuid" ] || { echo "no executable with uuid $uuid in $exe (it was built elsewhere or pruned)" >&2; exit 2; }
  exe=$exe/$uuid
fi
text=$(llvm-objdump --macho --private-headers "$exe" | awk '/segname __TEXT$/{getline; print $2; exit}')
grep -oE '\[bonk\] +(pc |lr )?\+0x[0-9a-f]+' "$log" | while read -r _ a b; do
  off=${b:-$a}; off=${off#+}
  addr=$(printf '0x%x' $((text + off)))
  sym=$(llvm-symbolizer --obj="$exe" --demangle "$addr" | head -n1)
  [ "$sym" = "??" ] && sym="(outside the executable: system library)"
  printf '%-12s %s\n' "+$off" "$sym"
done
