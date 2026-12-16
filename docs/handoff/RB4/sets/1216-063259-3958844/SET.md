# Wave set RB4/1216-063259-3958844

- status: NOT QUEUED; last wave result: REJECTED in wave 1216-111229:culprit: unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0
- submitted: 2026-12-16 06:32:59
- base baseline: 9e90d4d7d41553a1
- --after: (none)
- files: 11 changed

## Description

RB4 (rbt switch W4): tools/osimg, a standalone linker that turns rbt AOT modules (RBTAOTM1 .rbo, v1+v2 incl. symbol Align) into a UEFI PE32+ BOOTX64.EFI. Layout: .text (UEFI stub + module texts), .rdata (rodata + merged RBTGCTB1 between __gctable/__gctable_end), .data, .reloc (DIR64 for every absolute address; ImageBase 0x140000000, never RELOCS_STRIPPED). Applies CallRel/LeaRel (rel32/rel8), Abs64 at Imm64 sites and .rodata/.data Abs64 data relocs; unresolved/duplicate-exported symbols are hard errors; weak defaults for __rbt_heap_literals(_size)/__rbt_functable; --map. UefiStub.fs adapted from compiler/BootImage.fs (GOP, legacy GOP at phys 0x1000, boot-info page v3, memory map, 8 MiB boot window via AllocateAnyPages at +0x90/+0x98, ExitBootServices) then calls rt_kernel_start(RDI=bootInfo, RSI=entry, default <main>) per the contract agreed with RC/RB3. Pe.fs is a generic PE32+ writer with no osimg deps (candidate to move into rbt). New files only (tools/osimg/*, scripts/test_osimg.sh); fsc's compiler is untouched (osimg compiles compiler/{BinaryWriter,Encoding,X64Codec}.fs). Claim scripts/test_osimg.sh: osimg selftest; a hand-assembled module (every reloc kind, Align-64 unit) boots on OVMF and prints OSIMG HELLO PASS; an rbtc-compiled F# module (fixture tools/osimg/test/fib.rbo.b64 from rbt fsc-os 0ffa9144) linked with a stand-in runtime prints 'rbt: fib 6765' and <main> returns 42. Local selftest PASS.

## Claims (tests)

    bash scripts/test_osimg.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
