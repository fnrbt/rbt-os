# Track K handoff: fsc compiler owner (wind-down 2026-12-16)

## Ownership
- compiler/*.fs, compiler/fsc.fsproj, compiler/tests/test_*.fsx, compiler/tests/int32/*, harness/fsc/*.
- NOT os/, fakegpu/, scripts/, docs/handoff/ (exception: docs/handoff/RBT/OS_TRACKS.txt, now replaced by RC.9).
- fsc is being retired in favour of rbt-compiler (../rbt-compiler, fsc-os branches). Time-box compiler work; check with main if a task grows.

## Landed today (2026-12-16)
- Kdoc, K3, K4 (wave 1216-080639): type abbrevs, option members, GC torture guard, typeIdOf, xheap check.
- KU (units of measure: measured primitives/abbreviations -> base ints, *WithMeasure identity, int compare; measured int struct field = 4 B)
  and KM (Linearize per-function use counts: OS compile 16 GB -> ~0.7 GB) - wave 1216-095328, commit 31c8b3b.

## Pending sets (R exports them to docs/handoff/K/sets/)
| set | id | --after | claim |
|---|---|---|---|
| KV overlaySizeOf<'T> intrinsic | KV/1216-082558-3284827 | KU (landed) | test_overlay_size_of.fsx -> "overlaySizeOf ok" |
| KS signed struct fields (+ signed Bits 32) | KS/1216-082836-3360084 | KV | test_struct_signed.fsx -> "struct signed ok" (checks raw layout too) |
| KP --int32-report analysis | KP/1216-071500-1371899 | - | harness/fsc/int32_report.sh |
| KQ (P2a) --int32 prelude (Int32Prelude.fs, ADDR64) | KQ/1216-083122-3473358 | KP,KV | harness/fsc/int32_prelude.sh |
| KB (P2b) --int32 semantics (sx/zx normalization, shift &31, MIN/-1 throws) | KB/1216-111852-3646127 (rebased 11:18) | KS,KQ | int32_corpus.sh + test_int32_prelude --int32 |
| KD drop rbt-known-diff tags in divrem.fsx | KD/1216-112043-3685448 | RC.27,KB | int32_corpus.sh |
| KC ctx ProcBlock=224, ContextSize 232 (for RB8 rt.fs) | KC/1216-104420-2469330 | - | test_ctx_procblock.fsx |
| KN nested-module values in scripts (Flatten splice) | KN/1216-105136-2714131 (urgent) | - | test_nested_module_state.fsx |
| K claim path fixes (test_partial_app_mutable moved to compiler/tests) | K/1216-063854-4058504 | - | keep:K:1 fails on baseline until K lands |
| K2 | K2/1216-063853-4058125 | - | (noalloc claims) |

## URGENT open issue (gate will hit it)
RB7 landed os/rbt_prelude.fs, which contains `typeIdOf` (K4). compiler/Int32Prelude.fs (KQ) does not, so the
int32_prelude.sh parity check fails (seen in KX's selftest). This affects the KQ and KB claims (and KX).
Fix: add `[<CompilerIntrinsic("type_id_of")>] let typeIdOf<'T> () : int = 0` to Int32Prelude.fs at rbt's position
(and check overlaySizeOf's position matches), as KQ.2 (--next) or inside KX. Details: handoff/K/NOTES.txt.

## Unsubmitted work (handoff/K/)
- overlay/ = KX (cpuCmpxchg64, cpuReadFlags; RC + RB8 waiting on its id). Builds, tests pass locally; selftest failed
  only on the typeIdOf parity issue above. RB8 adds the 2 stubs to rbt_prelude.fs in a set --after KX,RB7.
- frozen-stage2-perproc-globals/ (frozen by main; collides with KC's ctx offsets), stage-followups/ (untested), types-a prototype.

## Open bugs (pre-existing fsc, independent of --int32; RC ruling: fix only if OS code hits one before the S5 flip)
- try/with around `a / 0` crashes the compiler (Dominators.computeDominators map lookup).
- printfn of an indexed byte-array literal element segfaults at runtime.
- printf %b -> 1/0, %f -> no decimals, %c -> number.
- test_ptr32_uefi rc 139 (known, both before and after KM).
- Ruled out: KM touchpad failure = T's input-ring overflow (fixed by Tb), not a miscompile.

## Next steps, in order
1. Fix the Int32Prelude typeIdOf parity (above); submit as KQ.2 --next or fold into KX; then submit KX --after KB
   (claim in NOTES.txt); send the KX id to RC (a03f98aecb829e11b) and RB8 (a2b735ca8e9e1662e).
2. Watch KV/KS/KP/KQ/KB/KD/KC/KN/K/K2 through gates; tell RC when KV/KQ/KB land.
3. When RC asks: anything else for the v1 layer. Run the corpus against rbt with INT32_CORPUS_RBT=<cmd that runs an .fsx> (NOT $RBTC: the gate sets that to raw rbtc).
4. P3 (per-file --int32 mode) only if cheap.

## Rulings to keep
- Wave protocol: w selftest then w submit; overlays only changed files at repo paths; never land yourself; use `w checkout` overlays (a .wave/base) - copies from old trees get refused or mis-merged.
- Builds only via tools/build/dn (B_REMOTE_BUILD=force) or b slot; no bare dotnet build; QEMU only via launchers.
- Never /tmp; TMPDIR in scratch. Never DISPLAY=:1. Kill only own PIDs (no pkill -f patterns).
- User rules: no compiler/runtime knowledge in OS code; F# units everywhere; only define ADDR64 for OS sources (RBT reserved for layer rt/stubs).
- int32 semantics: dotnet fsi is the reference; fsc/rbt divergences are bugs in the deviating compiler; rbt-known-diff tags only for agreed cases.
- Struct overlay rules (RC-confirmed): int/int16/sbyte/measured-int fields sign-extend; byte/uint16/uint32 and Bits N<32 zero-extend; a [<Bits 32>] int field sign-extends; measured int field is 4 bytes.
- Names: module-level values defined in >1 module are lowered as name@<module path> (setTopLevelDecls/memberName); never a silent shadow.
- Heap rule: no proc-heap pointers in module mutables.

## External inputs
None for track K (no firmware/Linux/Mesa versions). rbt pin moves come from RC (RC.27 -> rbt 4191659f).
