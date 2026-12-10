#!/usr/bin/env bash
# Game path, output root and the ILSpy binary are overridable through GAME / ROOT / ILSPY.
# A/B harness for Cpp2IL il_recovery quality.
#   usage: ab_cpp2il.sh <label> <path-to-Cpp2IL.dll> [asm1 asm2 ...]
# Runs the given build over BLOCKADE Classic, decompiles a fixed assembly subset with ILSpy,
# and prints comparable metrics.
set -eu

LABEL="$1"; shift
CPP2IL_DLL="$1"; shift

GAME="${GAME:-G:/Games/Steam/steamapps/common/BLOCKADE Classic}"
ROOT="${ROOT:-D:/Projects/Blockade/new/ab/$LABEL}"
ILSPY="${ILSPY:-$HOME/.dotnet/tools/.store/ilspycmd/11.2.0.10050/ilspycmd.win-x64/11.2.0.10050/tools/any/win-x64/ilspycmd.exe}"
if [ $# -gt 0 ]; then ASMS=("$@"); else
  ASMS=(Blockade.Client.dll Blockade.Net2.dll Assembly-CSharp-firstpass.dll Blockade.Contracts.dll GUPS.Serialization.Json.dll FPSAnimationFramework.Runtime.dll)
fi

rm -rf "$ROOT"; mkdir -p "$ROOT/dll" "$ROOT/cs" "$ROOT/logs"

echo "== [1/3] Cpp2IL ($LABEL)"
dotnet "$CPP2IL_DLL" --game-path "$GAME" --exe-name Blockade \
  --output-as dll_il_recovery --output-to "$ROOT/dll" \
  > "$ROOT/logs/cpp2il.log" 2>&1
sed -e 's/\x1b\[[0-9;]*m//g' "$ROOT/logs/cpp2il.log" > "$ROOT/logs/cpp2il.clean.log"

echo "== [2/3] ILSpy"
for a in "${ASMS[@]}"; do
  "$ILSPY" --disable-updatecheck --ignore-decompilation-errors -p \
    -o "$ROOT/cs/${a%.dll}" -r "$ROOT/dll" "$ROOT/dll/$a" \
    > "$ROOT/logs/ilspy_${a%.dll}.log" 2>&1 || true
done

echo "== [3/3] metrics"
CLEAN="$ROOT/logs/cpp2il.clean.log"
ok=$(sed -nE 's/.*([0-9]+)% of methods successfully decompiled \(([0-9]+) \/ ([0-9]+)\).*/\2 \3/p' "$CLEAN" | head -1)
set -- $ok; SUCC="${1:-0}"; TOT="${2:-0}"
printf '%-26s %s\n' "label"                "$LABEL"
printf '%-26s %s / %s\n' "methods decompiled" "$SUCC" "$TOT"
printf '%-26s %s\n' "too big (skipped)"   "$(grep -c 'is too big' "$CLEAN" || true)"
printf '%-26s %s\n' "stack not settling"  "$(grep -c 'Stack state not settling' "$CLEAN" || true)"
printf '%-26s %s\n' "decompile errors"    "$(grep -c 'Decompiling .* failed' "$CLEAN" || true)"
printf '%-26s %s\n' "dll count"           "$(ls "$ROOT/dll"/*.dll 2>/dev/null | wc -l)"

CS="$ROOT/cs"
printf '%-26s %s\n' "cs files"            "$(find "$CS" -name '*.cs' | wc -l)"
printf '%-26s %s\n' "cs lines"            "$(find "$CS" -name '*.cs' -exec cat {} + | wc -l)"
printf '%-26s %s\n' "IL type-mismatch cm" "$(grep -rho '//IL_[0-9a-f]*: Expected .*, but got [A-Za-z0-9]*' "$CS" 2>/dev/null | wc -l)"
printf '%-26s %s\n' "IL unknown-type cm"  "$(grep -rho 'Unknown result type' "$CS" 2>/dev/null | wc -l)"
printf '%-26s %s\n' "IL diagnostic cm"    "$(grep -rho '//IL_[0-9a-f]*: ' "$CS" 2>/dev/null | wc -l)"
printf '%-26s %s\n' "files w/ mismatch"   "$(grep -rl '//IL_[0-9a-f]*: Expected' "$CS" --include=*.cs 2>/dev/null | wc -l)"
printf '%-26s %s\n' "stub bodies (throw)" "$(grep -rl 'throw new Exception("Decompil' "$CS" --include=*.cs 2>/dev/null | wc -l)"
echo "-- top mismatch kinds --"
grep -rho '//IL_[0-9a-f]*: Expected .*, but got [A-Za-z0-9]*' "$CS" 2>/dev/null \
  | sed -E 's/.*Expected (.*), but got ([A-Za-z0-9]*)/\1 <- \2/' | sort | uniq -c | sort -rn | head -8
echo "OK: $ROOT"
