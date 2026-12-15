#!/usr/bin/env bash
# gpu_pin.sh [GPU_DIR]: print "<HEAD> <fingerprint>" of the gpu/ sources
# (default $ROOT/gpu).  HEAD is the containing repo's commit, informational
# only (wave candidate trees have none: "-").
# fingerprint = sha256 over the lines "<sha256 of file content>  <path>" for
# every file (or symlink, hashed through to its target's content) under
# GPU_DIR, path relative to it, sorted in byte order (LC_ALL=C), skipping
# .git and every path with a bin/, obj/ or __pycache__/ component and *.swp /
# *.swo.  No git involved, so it is the same in the shared tree, in wave
# candidate trees and in b's snapshots.  For a clean checkout it equals the
# old git-ls-files definition (shared with tools/build/b, track R).
set -euo pipefail
G="${1:-$(dirname "$(realpath "${BASH_SOURCE[0]}")")/../gpu}"
G="$(cd "$G" && pwd)"
export LC_ALL=C
head=$(git --no-optional-locks -c core.fsmonitor=false -C "$G" rev-parse HEAD 2>/dev/null || echo -)
fp=$(cd "$G" && find . -name .git -prune -o \( -type f -o -type l \) -print0 |
     sed -z 's|^\./||' |
     grep -zv -E '(^|/)(bin|obj|__pycache__)/|\.sw[po]$' | sort -z |
     while IFS= read -r -d '' p; do
         printf '%s  %s\n' "$(sha256sum < "$p" | cut -d' ' -f1)" "$p"
     done | sha256sum | cut -d' ' -f1)
echo "$head $fp"
