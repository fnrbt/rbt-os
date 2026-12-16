# Wave set RB3.3/1216-095424-808975

- status: PENDING (queued); never gated
- submitted: 2026-12-16 09:54:24
- base baseline: a3fadb63b9771fd3
- --after: RB3.2 RC.16
- files: 3 changed

## Description

RB3.3 (OS layer v1: new os/stubs.fs, the native-entry contract; after RB3.2, RC.16). files.txt: right after hw.fs (before page.fs/rt.fs: rt.fs irqWaitAlloc uses the wake stubs). Exports: CodePtr (int64<code>), stubsInit idtBase cs lapicEoi arena arenaBytes (proc.fs idtInit hands over IDT page, CS, LAPIC EOI MMIO and an executable page arena), stubInstall name template patches / stubPatch64 / stubFree (64-byte units, per-size free lists), idtSetEntry (interrupt gate), isrWakeStub vector counter (lock inc qword [counter]; EOI; iretq; RAX only) and isrWakeMaskStub vector counter reg off value (+ one 32-bit MMIO write before EOI: INTx mask) for RB8's irqWaitAlloc, isrEntryStub vector entry (F# ISR template: GPRs, FXSAVE, CLD, call entry, FXRSTOR, EOI, IRETQ; rt.fs isrFsharp installs it), cpuEnterCode (AP entry: RDI = perCpu {ctx; SP; FP; RBX}; R14/R12 per compiler), callCode0..3 (rbt: raw SysV calls; fsc: RB8 placeholders). Nothing calls it yet. Claims: test_stubs_rbt.sh (pinned rbtc compiles stubs.fs + probe, nothing undefined; template patch slots checked against their mov-imm64 opcodes) and the fsc EFI build with stubs.fs in files.txt.

## Claims (tests)

    bash scripts/test_stubs_rbt.sh
    bash -c "tools/build/b path efi"

## Selftest of this exact set

PASS 2026-12-16 09:54:11 in selftest-RB3.3-1216-091028

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
