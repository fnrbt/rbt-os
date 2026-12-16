# Wave set R/1216-030001-3420877

- status: PENDING (queued); never gated
- submitted: 2026-12-16 03:00:01
- base baseline: 4621b735a444536a
- --after: JB
- files: 1 changed

## Description

R: check_all item os-virtio-desktop (coordinator): scripts/test_os_desktop.sh with DEVICES="virtio bochs" -- stock QEMU + OVMF, headless, no fake GPU; goldens fakegpu/harness/reference/os_desktop_{virtio,bochs}.png. The user's stock-QEMU desktop milestone gate. Runs in both tiers (phase 2, next to multi-quick); reuses the pinned EFI (B_PIN_EFI, same os/files.txt); SKIP (rc 77) if the script is absent.

## Claims (tests)

    ONLY='^os-virtio-desktop$' RETRY=0 bash fakegpu/harness/check_all.sh quick

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
