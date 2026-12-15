# Track K handoff: fsc compiler

## Owns
- The compiler, everything under compiler/: *.fs, fsc.fsproj and compiler/tests/test_*.fsx. Before Z's move (commit 55b199b) this lived at the repo root.
- harness/fsc/: repro.sh, plus duptype.sh and xheap.sh (pending).
- The globals and message-struct design: docs/globals-design.md.
- Not owned: os/, fakegpu/, scripts/.

## Landed
- K/1214-225525-3457517: reproducible builds (os.efi and win32 byte-identical across directory and cwd) and the partial-application fix (test_partial_app_mutable). Landed in wave 1214-233440.
- K2/1214-232808-3928605: the NoAlloc checker (NoAllocCheck.fs, test_noalloc, harness/noalloc). Landed in the same wave.
- Earlier rounds: value names made distinct as name@Module across files; GC stale-slot fix.

## Pending wave sets
- Kdoc/1215-032717-2162364: docs/globals-design.md only. No --after.
  - Claim: `grep -q "Message kind registry" docs/globals-design.md`.
  - The registry has ranges for J3 0x03xx, J 0x04xx, E 0x0Dxx and WF 0x0Exx. Tracks add rows in their own sets.

## Unsubmitted work (handoff/K/, see NOTES.txt there)
1. **K3** (handoff/K/stage-K3, and also inside overlay/). Lower.fs and CodeGen.fs:
   - stripAbbr: strip FCS type abbreviations before type tests. This fixes `i * 2` lowering to a missing op_Multiply in C's churn repro. Test: test_type_abbrev.
   - Option/list members: IsSome, IsNone, Value, list Length. Also, FCS's `Application(propertyGetter, [unit])` lowers to the getter itself, for property getters only. Test: test_option_members.
   - The DUPTYPE compile error for the same type name in two modules. Test: harness/fsc/duptype.sh.
   - GC torture guard: no torture collection while ctx[160] GcActive != 0. Test: test_gc_torture_guard, run with FSC_GC_TORTURE=1.
   - VMX/SVM codegen fixes for H:
     - setbe status in vmxon, vmptrld, vmclear, vmwrite and invept;
     - vmwrite operand order;
     - vmrun_regs loads the full register set;
     - spill caller-save registers before VMRUN.
2. **K4** (overlay/ = K3 + K4). Lower, CodeGen, ObjectLayout and Main:
   - FSC_XHEAP=1 check on stores of reference values into module globals. It calls the user's `xheapCheck addr name`, or executes UD2 if there is none.
   - Per-type typedesc ids, so every object of a record type gets the same typeId.
   - The `typeIdOf<'T> ()` intrinsic, which M needs for the BufRef spawn copy.
   - **The ICmpU fix.** CodeGen's genBinOp had no case for unsigned compares and fell through to a silent `int3`. Found with gdb. It now uses setb/setbe/seta/setae.
   - Tests: harness/fsc/xheap.sh and test_type_id_of.
3. **Follow-ups (a), (b), (c)** (handoff/K/stage-followups, UNTESTED, approved by the coordinator):
   - (a) genBinOp's catch-all is now a compile error. A call to an unknown function now prints a warning (it still compiles to int3).
   - (b) Unsigned compares, min/max and `>>>` for byte/uint16/uint32/uint64 use the unsigned ops. uint32/uint16/byte conversions of ints mask the value.
   - (c) test_unsigned.fsx covers:
     - typed literals 0xFF111111u and 0xFF111111UL zero-extended;
     - int32 hex sign-extended, as F# defines it;
     - ptrRead32 zero-extended;
     - compares across 2^31 and 2^63;
     - shifts and narrowing.
4. **Types (a)**: rename duplicate type names to Name@Module. It's a prototype patch only (types-a-rename-prototype.patch on the old root layout) with test_dup_type_names.fsx.

## Open bugs and evidence
- **uint arithmetic is not truncated to its width.** Codegen ignores the width on IAdd/ISub/IMul and similar ops, so 0xFFFFFFFFu + 1u = 0x100000000. IDivU and IRemU are never emitted, so unsigned division is signed. Not fixed; it needs width-aware masking or 32-bit ops.
- **Old "fragile codegen" notes in memory** (nested if/elif, while inside an if branch): never reduced to a repro. The coordinator asked for minimal tests and a real fix. Ruled out: they are *not* the ICmpU cause, which was only my own XHEAP emission.
- **XHEAP check in host programs.** In a single-heap program every store of a young object into a global counts as a hit, so FSC_XHEAP=1 is only meaningful for OS procs with GcActive set correctly. PID 0 must set ctx[160]=1, which is in M2.

## Next steps, in order
1. Rebuild with handoff/K/overlay on the current tree. Run:
   - compiler/tests/*;
   - the OS build (also with FSC_XHEAP=1, to list hits);
   - harness/fsc/repro.sh;
   - the fuzz gate.
   Then submit K3 (stage-K3) and K4 (the rest) --after K3. If you prefer, submit them as one set.
   Claims:
   - each new test gives `Result: 0`;
   - `FSC_GC_TORTURE=1 ... test_gc_torture_guard.fsx`;
   - `bash harness/fsc/duptype.sh`;
   - `bash harness/fsc/xheap.sh`.
2. When K4 lands:
   - tell M that typeIdOf is in;
   - tell R about the full-tier gate item: build the OS with FSC_XHEAP=1 and boot smp1, smp4, desktop/console, net and storage, routing hits to the owning tracks.
3. Test the follow-ups (a)(b)(c). Build, then run test_unsigned, the full suite and the OS build. Watch for the new compile error and the "unknown function" warnings in OS code. Then submit.
4. Globals stages 1+2 (docs/globals-design.md): [<Shared>]; a per-proc block at ctx+1024 with $rt_globalsSize, PtrMap, Seed and InitRefs, and a cheneyCollect root scan. Behind FSC_PERPROC_GLOBALS=1; Win32 keeps the old lowering. M is waiting for $rt_globalsSeed and $rt_globalsInitRefs to wire into procSpawnInto.
5. Types (a): port the prototype patch.
6. The remaining stages: [<Unsafe>]/[<NoRef>], [<Message(kind)>] with tails, the immutable-array lint, then the default-on flip as a coordinated wave with M.
7. Reduce the fragile-codegen notes to minimal tests and fix them. Also fix uint width truncation and unsigned division.

## External inputs
None. No firmware, mdai or external versions involved.
