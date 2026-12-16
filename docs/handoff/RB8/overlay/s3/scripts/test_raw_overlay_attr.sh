#!/usr/bin/env bash
# Claimed test (track RB7): the OS memory-overlay records carry [<RawOverlay>] (rbt-compiler
# requires it; fsc ignores it). Checks the seven types still declared, by name (pci.fs MsixEntry went with pci_compat.fs, RB8 S3), and that the
# attribute is declared (os/addr.fs, RC.4). The fsc build itself is the gate's.
set -u
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
fail=0
grep -q "RawOverlayAttribute" "$R/os/addr.fs" || { echo "FAIL: RawOverlayAttribute not declared in os/addr.fs"; fail=1; }
for spec in virtio.fs:VirtioCommonCfg xhci.fs:Trb xhci.fs:ErstEntry xhci.fs:XhciSlotCtx \
            xhci.fs:XhciEpCtx xhci.fs:XhciInputCtrlCtx xhci.fs:XhciIntr; do
  f=${spec%%:*}; t=${spec#*:}
  if grep -B1 -E "^type $t = " "$R/os/$f" | head -1 | grep -q '^\[<Struct; RawOverlay>\]'; then
    echo "PASS: $t ($f)"
  else
    echo "FAIL: $t in os/$f is not [<Struct; RawOverlay>]"; fail=1
  fi
done
[ $fail -eq 0 ] && echo "PASS: test_raw_overlay_attr" || { echo "FAIL: test_raw_overlay_attr"; exit 1; }
