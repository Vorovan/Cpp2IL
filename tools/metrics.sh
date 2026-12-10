#!/usr/bin/env bash
# Compare decompiled C# trees: cs=/path/to/cs_root
set -u
CS="$1"
echo "root: $CS"
printf '%-24s %s\n' "cs files"      "$(find "$CS" -name '*.cs' | wc -l)"
printf '%-24s %s\n' "cs lines"      "$(find "$CS" -name '*.cs' -exec cat {} + | wc -l)"
printf '%-24s %s\n' "Expected-casts" "$(grep -rho '//IL_[0-9a-f]*: Expected .*, but got [A-Za-z0-9]*' "$CS" 2>/dev/null | wc -l)"
printf '%-24s %s\n' "Unknown-type"  "$(grep -rho 'Unknown result type' "$CS" 2>/dev/null | wc -l)"
printf '%-24s %s\n' "files w/ IL cm" "$(grep -rl '//IL_' "$CS" --include=*.cs 2>/dev/null | wc -l)"
printf '%-24s %s\n' "NoteDecompilerIssue" "$(grep -rho 'NoteDecompilerIssue' "$CS" 2>/dev/null | wc -l)"
printf '%-24s %s\n' "empty bodies"  "$(grep -rlP '\{\s*\}' "$CS" --include=*.cs 2>/dev/null | wc -l)"
