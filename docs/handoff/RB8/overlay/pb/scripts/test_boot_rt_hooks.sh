#!/bin/bash
# Claim (RB8, rt.fs hook install): the kernel installs rt.fs's fsc hooks (proc.fs procRtHooksInit)
# before the first spawn, so rt's selfPid/procBlock work at boot: boots under KVM (scripts/os_kvm.sh)
# and expects "[RT] hooks: selfPid=0 procBlock ok", "[RT] proc block ok" (a proc spawned through rt.fs
# spawnProc finds its block with one ctx load, equal to the lookup by pid) and no "hook not installed".
# The boot's own verdict is informational only (later stages may fail for known, unrelated
# reasons: baseline L ring-3 #GP, 2026-12-16).
set -u
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
W="$R/.cache/boot-rthooks-$$"; mkdir -p "$W"; trap 'rm -rf "$W"' EXIT
SMP=${SMP:-1} WORKDIR="$W/run" bash "$R/scripts/os_kvm.sh" > "$W/os_kvm.out" 2>&1
echo "os_kvm rc=$? (informational): $(tail -1 "$W/os_kvm.out" | cut -c1-160)"
LOG="$W/run/serial.log"
[ -s "$LOG" ] || { echo "FAIL: no serial log"; tail -5 "$W/os_kvm.out"; exit 1; }
fail=0
if tr -d '\r' < "$LOG" | grep -a -q '^\[RT\] hooks: selfPid=0 procBlock ok$'; then echo "PASS: rt hooks live at boot"
else echo "FAIL: no '[RT] hooks: selfPid=0 procBlock ok'"; grep -a '^\[RT\]' "$LOG" | head -3; fail=1; fi
if tr -d '\r' < "$LOG" | grep -a -q '^\[RT\] proc block ok$'; then echo "PASS: spawned proc's procBlock"
else echo "FAIL: no '[RT] proc block ok'"; grep -a '^\[RT\]' "$LOG" | head -3; fail=1; fi
if grep -a -q 'hook not installed' "$LOG"; then echo "FAIL: a hook was called before install"; grep -a -A1 'hook not installed' "$LOG" | head -4; fail=1
else echo "PASS: no uninstalled hook called"; fi
[ $fail -eq 0 ] && echo "PASS: test_boot_rt_hooks" || { echo "FAIL: test_boot_rt_hooks"; exit 1; }
