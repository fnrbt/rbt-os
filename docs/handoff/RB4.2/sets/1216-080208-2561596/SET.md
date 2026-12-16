# Wave set RB4.2/1216-080208-2561596

- status: PENDING (queued); last wave result: DEFERRED in wave 1216-111229:stays queued for the next wave: depends on rejected RC.7, RB4 (unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0)
- submitted: 2026-12-16 08:02:08
- base baseline: a8fc7cfc0a418488
- --after: RB4 RC.7
- files: 3 changed

## Description

RB4.2 (rbt switch W4): claim scripts/test_osimg_rbtc.sh boots a real rbtc --kernel image. The pinned $RBTC (tools/build/rbt.pin, RC.7 = fsc-os 51b01f63) compiles tools/osimg/test/fib.fs in kernel mode (OUT.rbo + OUT.kernel.rbo + OUT.runtime.rbo: program, kernel stubs, rbt runtime with rt_kernel_start); osimg links the three into BOOTX64.EFI and it must print 'rbt: fib 6765' on COM1 under OVMF/q35 with no fault text. Fails loudly (EFI BUILD FAILED) if RBTC is unset/not executable or any build/link step fails; never skips. osimg: linking the stand-in runtime minirt next to a real runtime (duplicate rt_* exports) now says so ("minirt is osimg's stand-in runtime; with rbtc --kernel output link OUT.rbo + OUT.kernel.rbo + OUT.runtime.rbo only") instead of a bare duplicate-export error; selftest case added. REMOVES RB4: the two inline 'exported by several modules' failwithf calls in tools/osimg/Link.fs, replaced by the dupExport helper (same text when minirt is not involved).

## Claims (tests)

    bash scripts/test_osimg_rbtc.sh
    bash scripts/test_osimg.sh

## Selftest of this exact set

PASS 2026-12-16 08:01:56 in selftest-RB4.2-1216-071321

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
