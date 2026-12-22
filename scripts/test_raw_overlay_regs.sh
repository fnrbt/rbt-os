#!/usr/bin/env bash
# The RBT kernel and .NET register checker share one register layout.
# The host prelude must supply the marker exactly once, even after merging sets.
set -u
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
F=$R/models/gpu/regs/intel_regs.fs
fail=0
if [[ $(grep -c '^type RawOverlayAttribute(' "$R/models/gpu/regs/HostPrelude.fs") != 1 ]]; then
    echo "FAIL: expected exactly one RawOverlayAttribute in HostPrelude.fs"
    fail=1
fi
bare=$(grep -n '^\[<Struct>\]' "$F" | cut -d: -f1 | tr '\n' ' ')
n=$(grep -c '^\[<Struct; RawOverlay>\]' "$F")
if [ -n "$bare" ]; then echo "FAIL: [<Struct>] without RawOverlay at intel_regs.fs lines $bare"; fail=1; fi
if [ "$n" -lt 37 ]; then echo "FAIL: only $n [<Struct; RawOverlay>] types (expected >= 37)"; fail=1; fi
[ $fail -eq 0 ] && echo "PASS: test_raw_overlay_regs ($n register structs)" || { echo "FAIL: test_raw_overlay_regs"; exit 1; }
