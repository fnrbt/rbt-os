---
name: bugs-to-investigate
description: Resolved 2026-05-13 — both open ring-3-era bugs were the same genBranching state-reset issue
metadata:
  node_type: memory
  type: project
  originSessionId: 23f5f174-292d-4cbb-9795-687c8cff0918
---

# Resolved: both ring-3-era bugs (May 2026)

Both bugs documented here turned out to share one root cause in `CodeGen.fs`. Fix committed in the same session that wrote this update; details preserved for context if a similar regression appears.

## Root cause

The WIP `genBranching` for `Low.MultiLabel` added a `restoreBaseState ()` call at the start of each block in the for-loop, snapshotting `FreeRegs`/`StackOffset`/`VRegLoc`/`VRegUses`/`VRegIsPtr` before any block ran and resetting between blocks.

After `restoreBaseState ()` the override loop reads `LabelLocs[name]` and re-points each entry to wherever the Gotos reconciled it. That iteration adds `r` to `FreeRegs` when a VReg's old location is `InReg r` and the new location differs — but it never *removes* `r` from `FreeRegs` when some other VReg's new location is that same `r`. After a register-swap reconciliation (X went R10→R11, Y went R11→R10), both R10 and R11 end up in `FreeRegs` while still occupied. Subsequent `allocate` reuses them, scribbling over live values.

Symptoms diverged because the corruption depended on which two VRegs got swapped and where their values were used: bug #1 surfaced as a #GP inside `virtioBlkInitQueue` arithmetic; bug #2 surfaced as a #PF at `CR2=0x10000_0000_2038` somewhere in `umMaterializeElf` / `umElfLoad`. Both moved around as kernel size changed because the swap pattern depends on which registers the allocator hands out, which depends on prior code.

Standalone repro that I bisected to inside `if vblkFound = 1`:
```fsharp
let nb = vblkBar0
let a = nb + 1
let b = nb + 2
let c = nb + 3
let _ = a + b + c   // <- this triggered control-flow garbage
```
With 2 lets it boots; with 3 it skips chunks of subsequent top-level statements (silent jump past several `putS` calls). Verified by reverting just the genBranching state-reset hunk — bug disappears, full kernel boots clean.

## Fix

Removed the `restoreBaseState ()` mechanism in `genBranching`. State now flows forward across blocks again (the pre-WIP behavior). Kept the other related changes:
- `FuncName` on `AllocCtx` (for better failwithf messages)
- `failwithf` (instead of warn+xor) for missing-VReg cases
- New intrinsics: `cpu_read_rsp`, `cpu_lgdt`, `cpu_ltr`, `cpu_swapgs`, `cpu_write_cr3`, `ptr_read32_off/idx`, `ptr_write32_off/idx`
- `failwithf` for unknown compiler intrinsics

Also restored what the workarounds had hidden:
- `os/kernel.fs`: full virtio-blk init (queue + DRIVER_OK + sector-0 read + boot-sig check)
- `os/usermode.fs`: `umLog` lines kept as ordinary tracing (no longer load-bearing)

## Verification

`bash os/run.sh` end-to-end output (with virtio-blk attached) now prints:
- `[BLK] Queue sz=256`, `[BLK] Sector 0: eb 3c 90 …`, `[BLK] Valid boot sig`
- full `[UM] gdt/tss/.../cls`, `[ELF] entry=…`, `[LAPIC] Init`, `[IDT] Init`
- `Hello from C in ring 3!`

Suspects we ruled out:
- `ptr_read32_idx`/`ptr_write32_idx` codegen: looked suspicious but the bug reproduced with only `IAdd` ops involved, not these intrinsics. Their codegen still has the theoretical "loadAtomTo Reg.RCX twice for different args" smell, but in practice the allocator never places VRegs in RAX/RCX/RDX (those aren't in `allocatableRegs`), so the second load doesn't actually clobber anything used by the first.
- Large array literals (`helloElf : int[]` of 4712 elems): not the trigger; bug #2 happened in `umMapUserVa`'s int arithmetic path, where the LabelLocs swap pattern landed.
