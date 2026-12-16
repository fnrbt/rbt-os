# Wave set RB2.2/1216-110658-3146820

- status: PENDING (queued); never gated
- submitted: 2026-12-16 11:06:58
- base baseline: ea557cab4088cfdf
- --after: RB2 RB3.5 RB3.9 RB3.11
- files: 4 changed, deleted: scripts/rbt_div_trap.fs

## Description

RB2.2 (follow-up to RB2; after RB2, RB3.5, RB3.9, RB3.11): the div-trap claim now runs the real OS exception path.
- REMOVES RB2: the TEMPORARY stand-in kernel scripts/rbt_div_trap.fs (deleted). That was its removal trigger.
- What scripts/test_rbt_div_trap.sh compiles with the pinned rbtc --kernel (-d ADDR64 -d RBT):
  - the layer files rbt_prelude, rc_attrs, units, raw, addr, time, hw, stubs, rt_str, rt_boot, rt;
  - scripts/rbt_div_trap_standin.fs: a test-only page allocator over the UEFI memory map and a polled COM1 console. It stands in for the names rt.fs takes from page.fs and base.fs, which are not rbt-clean yet, and goes when they are;
  - scripts/rbt_div_trap_main.fs.
- What the kernel does:
  - stubsInit + lidt, then excStubsInstall (RB3.5: vectors 0..31 go to rt.fs onCpuException on the kernel heap);
  - spawnWith of two native procs: ctlproc divides 1000 / 1 and must return 1000; divproc divides 1000 / 0, with both operands read from memory the kernel wrote.
- Expected result: rbt #54 throws DivideByZeroException, nothing catches it, and the AOT throw is ud2. COM1 must show rt's "[PANIC] #UD (vector 6) err=0x... rip=0x... in proc divproc (pid N)" after the control's quotient.
- Fails if the division returned, if any panic precedes the control's quotient, if another vector fires, or if there is more than one panic.
- Isolated (ring-3) half: a declared SKIP naming the S4 pieces; RBT_S4=1 turns it on.

## Claims (tests)

    bash scripts/test_rbt_div_trap.sh

## Selftest of this exact set

PASS 2026-12-16 11:06:52 in selftest-RB2.2-1216-110629

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
