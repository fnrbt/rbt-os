#!/usr/bin/env bash
# Claimed test (track RB7): every [<Struct>] register type in fakegpu/regs/intel_regs.fs (compiled
# into the OS by fsc and into fakegpu/regs/RegsCheck by .NET) carries [<RawOverlay>], which
# rbt-compiler requires; the .NET prelude (HostPrelude.fs) declares the attribute. The fsc OS build
# and RegsCheck run in the gate itself.
set -u
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
F=$R/fakegpu/regs/intel_regs.fs
fail=0
grep -q "^type RawOverlayAttribute" "$R/fakegpu/regs/HostPrelude.fs" || { echo "FAIL: HostPrelude.fs does not declare RawOverlayAttribute"; fail=1; }
bare=$(grep -n '^\[<Struct>\]' "$F" | cut -d: -f1 | tr '\n' ' ')
n=$(grep -c '^\[<Struct; RawOverlay>\]' "$F")
if [ -n "$bare" ]; then echo "FAIL: [<Struct>] without RawOverlay at intel_regs.fs lines $bare"; fail=1; fi
if [ "$n" -lt 37 ]; then echo "FAIL: only $n [<Struct; RawOverlay>] types (expected >= 37)"; fail=1; fi
[ $fail -eq 0 ] && echo "PASS: test_raw_overlay_regs ($n register structs)" || { echo "FAIL: test_raw_overlay_regs"; exit 1; }
