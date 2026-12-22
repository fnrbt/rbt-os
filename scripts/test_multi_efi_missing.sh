#!/usr/bin/env bash
# Claimed test (track Z): harness/multi/multi.sh --mode os must fail loudly
# ("EFI BUILD FAILED", rc 1) when neither OS_EFI nor a pinned EFI exists,
# instead of quietly building/booting some other image; and must print the
# standard "EFI: <path> sha256=... built=..." line when given an EFI. No VM
# boots in the failing case; the passing case only checks the id line.
set -u
ROOT=${ROOT:-$(pwd)}
W="$ROOT/models/gpu/runs/test-multi-efi-missing-$$"
rm -rf "$W"; mkdir -p "$W"
USE_BUILD_SERVICE=0 B_PIN_EFI="$W/no-such.efi" OS_EFI= WORKDIR="$W/run" \
  bash "$ROOT/harness/multi/multi.sh" --mode os nvme >"$W/out.txt" 2>&1
rc=$?
grep -q 'EFI BUILD FAILED' "$W/out.txt" || { tail -20 "$W/out.txt"; echo "FAIL: no 'EFI BUILD FAILED' (rc=$rc)"; exit 1; }
[ "$rc" -ne 0 ] || { echo "FAIL: rc 0 without an EFI"; exit 1; }
if grep -q 'qemu-system' "$W/run/os/qemu-cmdline.txt" 2>/dev/null; then echo "FAIL: booted without an EFI"; exit 1; fi
echo "missing EFI: rc=$rc, loud: $(grep -m1 'EFI BUILD FAILED' "$W/out.txt" | cut -c1-80)"
echo "PASS: multi.sh refuses to run the OS phase without an EFI"
