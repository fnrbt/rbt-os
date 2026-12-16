# RB2 handoff (2026-12-16 wind-down)

RB2 is the rbt-compiler bring-up track. Its job is to make rbt compile and run what the OS needs (front-end semantics, intrinsics, AOT), and to prove the result in booted claims. RC merges RB2's rbt branches into rbt `fsc-os` and bumps `tools/build/rbt.pin`.

## What RB2 owns
- **rbt-compiler changes on the `fsc-os-w2*` branches:**
  - `compiler/FSharpFrontend/TypedLower.fs`: NoAlloc/NoAllocArg, integer division semantics, `str_char_unchecked`.
  - `compiler/FSharp/HighLangOptimize.fs`: `keepOutOfLine`.
  - `LowCodeGen`: the AOT uncaught-throw trap 0x52.
  - The AOT exec-interval guard and heap-entry roots.
  - Self tail calls.
  - The crypto-x64 pack and its AOT module.
  - `cpu_cmpxchg64` / `cpu_read_flags` checks.
- **fsc tree:**
  - `scripts/test_rbt_div_trap.sh`
  - `scripts/rbt_div_trap_main.fs`
  - `scripts/rbt_div_trap_standin.fs`
  - `scripts/rbt_div_trap.fs`. This is the temporary stand-in kernel; RB2.2 deletes it.

## rbt-compiler: branches and commits
- **Worktree:** `/home/dave/Dev/rbt-compiler-wt/w2`, currently on `fsc-os-w2y`. It is clean, with nothing uncommitted. Nothing was pushed, and nothing went to master.
- **Shared branch:** `fsc-os` is at `11503d06`, and every RB2 change below is in it. RC merges into it.

| CHANGES | branch | commit | content | in fsc-os as |
|---|---|---|---|---|
| #11 + crypto AOT | fsc-os-w2 | 7874be15 (and earlier) | crypto-x64 pack; crypto routines as a relocatable AOT module (Pack.routinesModule); symbol alignment; .data relocs | rebased copies: fe518030, 11bc5a57, 1f4648da, 560e5506, 7dd46599 |
| #47 | fsc-os-w2s2 | d3353c86 | AOT code calls closures without the JIT exec-interval guard | merged |
| #48 | fsc-os-w2s2 / w2s1c | a0851291 / 4af7dac5 | heap-entry roots: a root naming a local closure reaches its definition | 4af7dac5 |
| #51 | fsc-os-w2t | 61177bf7 | self tail calls become loops (constant stack) | 61177bf7 |
| #52 | fsc-os-w2n | bf0ec15f | `[<NoAllocArg>]` parameters | bf0ec15f |
| #54 | fsc-os-w2d | aea4406a | F# integer division throws like .NET (DivideByZero; Overflow for MIN / -1; a literal divisor other than 0/-1 is unchecked); an uncaught AOT throw is `ud2` (UncaughtExceptionTrap 0x52) | cherry-pick 4191659f (pin RC.27) |
| #55 | fsc-os-w2x | 53bffa94 | cpu_cmpxchg64 / cpu_read_flags parity with fsc KX + a 1000-step CAS run-time check | 53bffa94 (pin RC.32) |
| #56 | fsc-os-w2y | 11503d06 | [<NoAlloc>] functions stay out of line (`HighLangOptimize.keepOutOfLine`), so small bare [<NoAlloc>] bodies are checked; the `str_char_unchecked` intrinsic | 11503d06 (pin RC.33/1216-111325-3506896) |

There was no #53 from RB2 (a numbering collision on merge renumbered the division change to #54).

The branches fsc-os-w2b, w2b2, w2b3, w2e and w2s1 sit at 5c512101, an old rebase point. They are stale and hold no RB2-only work.

## Wave sets
- **Landed today:** none of RB2's own fsc sets. RB2's rbt work landed through RC's pin sets:
  - RC.27: #52, #54
  - RC.32: #55
  - RC.33: #56, pending
- **Pending:**
  - **RB2/1216-105958-2912842**, after RC.27 and RB4.2:
    - Claim: `bash scripts/test_rbt_div_trap.sh`.
    - It uses the temporary self-contained kernel `scripts/rbt_div_trap.fs`.
    - An uncaught F# exception (`x / 0`) in a native proc panics; it never returns garbage.
  - **RB2.2/1216-110658-3146820**, after RB2, RB3.5, RB3.9 and RB3.11:
    - Same claim, now on the real OS path: `stubs.fs` `excStubsInstall`, then `rt.fs` `onCpuException`.
    - Procs come from `rt.fs` `spawnWith`/`switchFromIdle`.
    - It deletes `scripts/rbt_div_trap.fs` (`.wave/delete`; the desc says "REMOVES RB2").
    - Its selftest passed.
    - Expected COM1 output: the control line `[DIVTRAP] control: ctlproc 1000 / 1 = 1000`, then exactly one `[PANIC] #UD (vector 6) err=0x... rip=0x... in proc divproc (pid N)`.
    - The ring-3 half is a declared SKIP (`RBT_S4=1` turns it on) until the S4 ring-3 port exists.
- **Indirect:** RC.33 pins #56. RB3.10 (base.fs port) and RB3.12 (`putS` via `strCharUnchecked`) were NOT submitted at wind-down. They are in `handoff/RB3/overlay/`, and RB3.12 goes after RB3.10 and RC.33.

## Unsubmitted work
None. Both overlays are in pending sets (`trackRB2/ov` = RB2, `trackRB2/ov2` = RB2.2), and the rbt worktree is fully committed.

Reference copies are in `handoff/RB2/`:
- `divtrap/`: the RB2.2 build/check scripts, the desc, the main and stand-in sources, and a sample `com1.txt`.
- `native-entry-migration.txt`: how each OS raw stub or fake-closure site moves to rbt's native-host ABI (call_raw*, rt_closure_entry + root_set, closure_thunk_write).
- `s1-base-port/`: an early base.fs-under-rbt port with PORT-NOTES. RB3.10 supersedes it, but the "why" list for each changed construct still applies.
- `s2/`: the S2 bring-up kernel source (two native procs, own heaps, process_switch, cleaners), for reference.
- `w2y-probes/`: NoAlloc repro inputs. `na3.fs` must FAIL to compile under rbtc >= 11503d06.
- `str-helpers-for-rb7.fs`: string helpers given to RB7.

## Open bugs and caveats
- **Division in [<NoAlloc>] code (a consequence of #54).** In [<NoAlloc>] code, `x / y` or `x % y` with a non-literal divisor is flagged, because it has an allocating exception path. Divide by literals there. RB3.11 already did this in `rtPanicPutDec`.
- **Small [<NoAlloc>] helpers will now fail (a consequence of #56).** OS code that only passed because small [<NoAlloc>] helpers were inlined will now fail the check after RC.33. Expect this in base.fs/rt.fs ports. The fix is in the OS code (no array literals, closures or variable divisions there), not the compiler.
- **`keepOutOfLine` is a global mutable.** TypedLower sets it in `buildEntryMainCore`, matching on names in `noAllocNames`, which is cleared per build. That set was already module-global, but if two front ends ever compile concurrently in one process, this would need to become per-compilation state.
- **The RB2.2 stand-in remains.** `scripts/rbt_div_trap_standin.fs` is a test-only bump page allocator plus polled console. It is still needed until `page.fs`/`base.fs` compile under rbt (RB3.10 / RB8). When they do, drop the stand-in and compile the real files in `test_rbt_div_trap.sh`.

## Next steps, in order
1. Watch RB2, RB2.2 and RC.33 land. If RB2.2 fails in a wave, use its claim log (`.cache/wave/waves/<wave>/.../claim_RB2.2_0.log`; it prints the COM1 lines). It depends on RB3.5, RB3.9 and RB3.11.
2. When RB3.10 (the base.fs port) and page.fs under rbt land, follow up with RB2.3: replace `scripts/rbt_div_trap_standin.fs` with the real files and delete the stand-in (desc: REMOVES RB2.2: stand-in).
3. When S4 (ring-3 under rbt) exists, turn on the declared ring-3 half of the div-trap claim (`RBT_S4=1`) and make it unconditional: an isolated proc's `x / 0` kills the proc, and the kernel goes on.
4. Crypto resync: when track C changes fsc's crypto generators, port them into rbt `compiler/Crypto` (CHANGES #11) on a new `fsc-os-w2*` branch.

## Rulings and practices to keep
- **rbt branches.** Each change goes on its own `fsc-os-w2*` branch from `fsc-os`:
  - Never commit to master, push, or run `.forge/publish-nuget`.
  - One logical change per commit, plus an entry in CHANGES-fsc-os.md.
  - Commit messages end with Co-Authored-By.
- **General changes only.** rbt is also a JS/wasm JIT, so nothing OS-only goes in shared paths. Skip the JS build.
- **Tests.**
  - Keep test-native green: `b slot -- bash trackRC/scripts/rbt_native.sh <tree> nocore`; the expected result is ALL 23 GROUPS PASSED plus `rbtc --kernel` with nothing undefined.
  - Every intrinsic gets a byte-level encoding check in test-native, plus a run-time check where SemispaceRuntime can execute it.
- **NoAlloc checks.** NoAlloc test cases must use `AotFrontDoor.builtinEffects()`, not `BuiltinRegistry.empty`. With the empty registry, everything gets blamed.
- **Builds and VMs.**
  - Heavy builds go through `tools/build/b slot`.
  - Don't hold a build slot while waiting for a VM.
  - Boot VMs outside the slot.
  - S-gate boot tags must match s1..s5 AND contain rbt or rb<digit> to get VM priority (e.g. `TAG=s2boot-rb2-x`).
- **Scratch and display.** Never use /tmp. Never use DISPLAY :1.
- **The fsc tree.** fsc is frozen except for critical fixes. Change the tree only through `tools/wave/w`, and a set that removes another set's code must say "REMOVES <track>:" in its desc.

## External inputs
None. RB2 uses no firmware, Linux, Mesa or IGT inputs.
