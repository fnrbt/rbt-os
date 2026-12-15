# Track Z handoff: repo consolidation

## What Z owned
Getting the repo into git and organizing it: importing ../gpu and ../fsc-amd, the root `.gitignore`,
the "commit everything" series and the `compiler/` move. Z owns no runtime code. Scripts and plans are in
`handoff/Z/` (copied from the scratch dir `trackZ/`).

## What landed (all on master in /home/dave/Dev/fsc)
First-parent order on top of `0a46dd4`:
- `6b0ea00` Add a real .gitignore; stop tracking bin/ and obj/ build output
- `73081a3` Compiler: crypto assembler, no-alloc checker, codegen and GC fixes
- `fbc8348` OS: drivers, ACPI, storage, display, ring-3 procs and build lists
- `0f7870d` fakegpu: emulated Intel Gen12 GPU (F# model, NativeAOT, QEMU device, harness)
- `afc337c` fakenic / `f2c5340` fakehid / `134104b` fakeusb / `e59110c` fakewifi
- `3bc0b87` harness / `44e7337` tools: b and w / `27ae2c4` Docs: review notes
- `bf9f693` Merge branch 'amd'. The 8 amd commits after 850fb6f: AMD vfio-user backend, amdgpu probe, compute
  dispatch decode/dumps. The 6 add/add conflicts were resolved by a 3-way merge against base 3003d3c, with no conflicts.
  The uncommitted changes in ../fsc-amd were already contained in master or deliberately superseded there,
  so none were ported.
- `a5a702c` Import ../gpu with history into gpu/. Its 9 commits were rewritten to the gpu/ prefix, plus `e512826`
  holding its uncommitted Intel Gen12 backend. The gpu_pin fingerprint is 64fc5cb5…, identical to ../gpu.
- `a7fedbf` fakegpu/Core references ../../gpu/src/Intel (in-repo)
- `59ed052` wave 1215-014613 (R's first per-wave commit)
- `55b199b` Move the compiler into compiler/ (build output stays at bin/Debug/net10.0); EnableDefaultItems=false
- `89dcf4b` Use repo-relative paths instead of /home/dave/Dev/fsc

Untouched as instructed: /home/dave/Dev/gpu and /home/dave/Dev/fsc-amd. Both are now redundant: everything
they contain is in fsc's history. Whether to delete them is the user's call.

## Verification of the compiler move (shared tree, 03:15-03:40)
- `dn build compiler/fsc.fsproj`: 0 errors. fsc and fsc.dll are at the repo-root bin/Debug/net10.0.
- The OS EFI built by the old-layout fsc (59ed052) and by the new one is **byte-identical** (29,958,144 bytes).
- `b build efi`: OK (key 9a489a88f8d66112e1b0).
- Core tests, repro.sh, noalloc, `w selftest Z - --test 'tools/build/b path fsc'`: see `handoff/Z/verify.log`
  (the run was in progress or cut short at wind-down).
- Earlier, clean-clone builds of the committed content (compiler and fakegpu/Core against in-repo gpu/) gave 0 errors.

## Pending / unsubmitted
- No pending wave sets of Z's own. `w remap --compiler` was applied to all 18 pending sets; none had
  root compiler paths, so their contents are unchanged and only their bases were remapped.
- G4's in-repo variant of scripts/gpu_pin.sh, scripts/gkpgen/* and os/gkp_comp.fs (at
  `trackG4/comp/ov_inrepo`) is G4's to submit. gpu/ is in w scope now.
- R's uncommitted tools/build/b and tools/wave/w changes (gpu-pin defaults to $ROOT/gpu, compiler/ layout
  support, remap, docs/examples scope, per-wave commits) are R's commit.
- `docs/BOOTSTRAP.md` (fresh-clone guide) is at `handoff/Z/docs/BOOTSTRAP.md`, for R to commit.

## Decisions still open for the user
1. The 3 reference blobs, `fakegpu/harness/reference/linux_i915.jsonl` (43 MB, 1.3 MB as xz) and
   `fakegpu/harness/reference/dma/*.bin` (13 MB), are gitignored, not committed. Commit them (xz?) or drop them.
2. Moving fake*/ into models/ was not done (465+ path references); not recommended while waves run.
3. Deleting or archiving ../gpu and ../fsc-amd.

## Gotchas found along the way
- The root fsc.fsproj's default MSBuild globs walked the whole 33 GB tree and embedded
  `fakegpu/native/meson/test_cases/csharp/.../TestRes.resx` into fsc.dll. Fixed by EnableDefaultItems=false.
- `fakegpu/harness/check_all.sh` used `ls test_*.fsx` from the repo root. After the move this would have
  silently run zero compiler tests; it now lists `compiler/tests/test_*.fsx`.
- `git merge -F -` does not read stdin; use a message file.
- `w guard` cannot be taken while a wave runs (it holds edit.lock for the whole wave). R froze wave 7 with
  SIGSTOP for the ~40 s commit window. R is adding `w land-hold` for next time.

## Next steps (in order)
1. R commits tools/build/b and tools/wave/w, then docs/BOOTSTRAP.md, and enables per-wave commits.
2. G4 submits the in-repo gkpgen/gpu_pin set and drops the gpu-head header.
3. K submits docs/globals-design.md (docs/ is in w scope now).
4. User decisions 1-3 above.

## External inputs
Nothing specific to Z. For the full fresh-host list (QEMU 11.1.4 sha256, IGT v2.6, host kernel 7.0.0-48-generic
+ modules + linux-firmware, OVMF, busybox, Mesa 26.3.2 for corpus regeneration, NuGet), see
`handoff/Z/docs/BOOTSTRAP.md`.
