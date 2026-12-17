#!/usr/bin/env bash
# Relinks testproj's IL2CPP Linux player library with *every* libil2cpp function kept.
#
# Unity's link drops runtime functions the test project never calls (--gc-sections + archive semantics), so
# those can't be matched against a game that does call them. We reuse Bee's own link response file and
# objects, but force all of il2cpp.a in (--whole-archive) and keep all sections. The result has symbols and
# DWARF, which serve as the "full runtime reference" for `bonkport match-runtime --ref`.
#
# usage: tools/relink-full-reference.sh [testproj-dir] [out-dir]
set -euo pipefail

repo=$(cd "$(dirname "$0")/.." && pwd)
proj=${1:-$repo/testproj}
out=${2:-$repo/work/testproj/reference-full}
bee=$proj/Library/Bee/artifacts

rsp=$(grep -l 'linker-output/GameAssembly.so' "$bee"/rsp/*.rsp | head -1)
[ -n "$rsp" ] || { echo "no GameAssembly link .rsp under $bee/rsp (build testproj for Linux IL2CPP first)" >&2; exit 1; }

lld=$(grep -oE -- '-fuse-ld="[^"]+"' "$rsp" | head -1 | sed -E 's/-fuse-ld="(.*)"/\1/')
clangxx=$(dirname "$lld")/clang++
[ -x "$clangxx" ] || { echo "toolchain clang++ not found next to $lld" >&2; exit 1; }

mkdir -p "$out"
mod=$out/link-full.rsp
# 1) no --gc-sections; 2) whole-archive il2cpp.a; 3) write output into our work dir.
sed -E \
  -e 's/ -Wl,--gc-sections//' \
  -e 's#("[^"]*/il2cpp\.a")#-Wl,--whole-archive \1 -Wl,--no-whole-archive#' \
  -e "s#-o \"[^\"]*linker-output/GameAssembly.so\"#-o \"$out/GameAssembly.so\"#" \
  "$rsp" > "$mod"

grep -q -- '--whole-archive' "$mod" || { echo "failed to rewrite il2cpp.a in $mod" >&2; exit 1; }
grep -q -- "$out/GameAssembly.so" "$mod" || { echo "failed to rewrite output path in $mod" >&2; exit 1; }

echo "linking full reference with $clangxx"
(cd "$proj" && "$clangxx" @"$mod")
ls -la "$out/GameAssembly.so"
