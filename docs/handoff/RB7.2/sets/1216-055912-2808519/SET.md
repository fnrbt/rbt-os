# Wave set RB7.2/1216-055912-2808519

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:59:12
- base baseline: 634da45f9fe4444f
- --after: RC.4 L M2 P V6 RB7
- files: 4 changed

## Description

RB7.2 (OS overlays for rbt): [<Struct>] -> [<Struct; RawOverlay>] on the 8 OS memory-overlay records (pci.fs MsixEntry; virtio.fs VirtioCommonCfg; xhci.fs Trb, ErstEntry, XhciSlotCtx, XhciEpCtx, XhciInputCtrlCtx, XhciIntr). rbt-compiler treats only [<RawOverlay>] records as views of memory; fsc ignores the attribute (declared in os/addr.fs by RC.4, hence --after RC.4; --after L,M2,P,V6 which also touch these files). Attribute lines only. Claim scripts/test_raw_overlay_attr.sh checks the 8 types by name.

## Claims (tests)

    bash scripts/test_raw_overlay_attr.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
