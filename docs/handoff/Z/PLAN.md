# Track Z plan: consolidate ../gpu and ../fsc-amd into fsc, add .gitignore, commit everything, organize

Status: PHASE 1 (plan only). No changes have been made to /home/dave/Dev/fsc, ../gpu or ../fsc-amd.
Every step below was dry-run in a scratch clone (`trackZ/clone`, `trackZ/gpu-import`).
Scripts: `trackZ/commit_series.sh`, `trackZ/merge_amd.sh`, `trackZ/gitignore.proposed`.

## 1. fsc-amd (branch `amd` plus its uncommitted changes)

**Branch history.** amd and master share history up to `850fb6f`, which master already contains.
amd has 8 more commits (3003d3c..7bfa7f2, 2026-05-12). They add the AMD vfio-user GPU backend
and the Linux amdgpu probe: VM walker, KFD, MSI-X, 256 MB VRAM, CS round-trip, compute
DISPATCH_DIRECT/INDIRECT decode, dispatch dumps with kernarg buffers, an inspector and a format
spec, and a roadmap. In total: 15 files, +7335 lines, all in scripts/, docs/, tools/ and .gitignore.
- Missing from fsc today: docs/amd_gpu_roadmap.md, docs/dispatch_dump_format.md,
  scripts/{check_amdgpu_probe_success.sh, drm_amdgpu_probe.c, run_linux_amdgpu_probe.sh},
  tools/inspect_dispatch.py.
- Identical in both: scripts/fake_gpu_ivshmem_host.py, scripts/make_amd_atom_rom.py.
- Diverged in 6 files (the fsc tree copied an early amd state and extended it for Intel i915):
  scripts/{fake_gpu_vfio_user.py, probe_linux_gpu_vfio_user.sh, run_fake_gpu_vfio_user.sh,
  run_fake_gpu_ivshmem.sh, drm_kms_probe.c} and docs/fake_gpu_qemu.md. A 3-way merge against
  base 3003d3c (the amd commit that added them) is **conflict-free for all 6**. The only net
  additions are AMD-only code: the dispatch decoder, the `--amdgpu-dispatch-dump-dir` and
  `--amdgpu-shader-peek-bytes` options, and two env knobs in the probe script. Intel paths are
  untouched and the merged .py parses.

**Uncommitted changes in ../fsc-amd** (24 source files in the compiler and os/, plus Crypto.fs
and REVIEW_NOTES.md): **nothing to bring over.** Each file was checked 3-way (base = amd HEAD).
- 9 files are fully contained in the fsc tree.
- In the rest, every amd line is in fsc except code that fsc deliberately removed or rewrote:
  - CodeGen `restoreBaseState` was removed as a bug fix (memory note bugs-to-investigate).
  - pci.fs scan loop, kernel.fs GPU test bars, tcp retransmit and APIC MSR lines were refactored.
  - StructuredAsm CCallAddr/CLeaLabel are now arch-aware.
- amd's Crypto.fs == master HEAD's Crypto.fs, which fsc replaced with Crypto{Asm,Hash,Aes,Chacha}.fs.
- REVIEW_NOTES.md is byte-identical.
- amd has no other untracked or ignored content of value.

**Proposal:** run `git merge --no-ff amd` to keep its history, and resolve with
`trackZ/merge_amd.sh`: .gitignore takes ours, the 6 add/add files get the 3-way merge above.
Simulated result: merge commit with 8 files, +2362/-1.

## 2. gpu (/home/dave/Dev/gpu, 9 commits plus uncommitted Intel backend)

**Proposal:** import with history, rewritten under `gpu/`, then merge with
`--allow-unrelated-histories`. Steps, all in scratch, read-only on ../gpu:
1. `git clone ../gpu`, then `filter-branch --index-filter` to the `gpu/` prefix. This keeps
   per-file history: `git log --follow gpu/src/Ir.fs` works.
2. Add one commit with the uncommitted work. File list = `git ls-files -c -o --exclude-standard`
   minus any bin/ or obj/ path component (G4's gpu_pin definition): 245 files, 168 added and
   11 modified. Contents: src/Intel/*, IntelBackend*.fs, IntelTests.fs, docs/gkp.md,
   tests/intel corpus (Mesa brw output), tools/intel.
   src/Intel/{bin,obj} are excluded: build output that ../gpu's .gitignore misses.
3. Merge into fsc. Verified: the gpu_pin fingerprint of the in-repo gpu/ equals today's ../gpu
   (`64fc5cb5…`). G4 confirms there are no private copies and that ../gpu holds all its work.

**Repoint consumers** (one coordinated set, landed right after the import):
- `fakegpu/Core/FakeGpu.Core.fsproj`: `../../../gpu/src/Intel/Gpu.Intel.fsproj` →
  `../../gpu/src/Intel/Gpu.Intel.fsproj`. A clean-clone build of Core with this change is being
  verified (see Verification).
- `scripts/gpu_pin.sh` and `scripts/gkpgen/regen.sh` (G4's, still in G4's overlay
  `trackG4/comp/ov`, not landed): default dir `$ROOT/gpu`, fingerprint only. The `gpu-head` check
  must go, because in-repo HEAD is the fsc HEAD and changes on every commit. **G4 agreed** and
  will switch both in the same set when told. The root .gitignore ignores bin/ and obj/ at any
  depth, so the fingerprint stays stable.
- `tools/build/b` (R):
  - the `../gpu/` snapshot/key logic (~lines 1259-1300, `gpu_pin`, `gpu-pin --snapshot`) becomes
    unnecessary: gpu/ is an ordinary in-repo input of the fakegpu component;
  - keep `b gpu-pin` as a fingerprint of `$ROOT/gpu` so G4's scripts keep working;
  - README line 45.
- `tools/wave/w` (R): add `gpu` to SCOPE_TOP_DIRS so G4 can submit gpu/ sets; `link_siblings`
  becomes a no-op.
- ../gpu stays where it is, read-only, and is no longer referenced. Deleting it is the user's call.

## 3. .gitignore

The proposed root file is `trackZ/gitignore.proposed`:
- bin/ and obj/ at any depth, __pycache__ and *.pyc, /.cache/
- `runs/`, `*.log` (except fakegpu/harness/reference/*.log)
- *.img *.qcow2 *.raw *.iso, os/esp/EFI/, os/esp/NvVars
- generated QEMU trees: fakegpu/qemu/{dl,src,build,prefixes}/ and the `prefix` symlink
- libvfio-user build: fakegpu/native/{src,meson,deps,build,prefix}/
- fakegpu/igt/out/: 57 MB of IGT binaries plus the shared-lib closure, rebuilt by igt/build.sh
- NativeAOT out/ and publish/, fakegpu/Native/test/host_test
- fakehid/{dl,tools,osdev/gen}/, user/hello.elf

The nested .gitignores stay (harmless). With the proposal applied, `git status --ignored` in the
clone leaves nothing unclassified.

**Untrack:** `git rm -r --cached bin obj` (67 tracked files, including the 19 MB
FSharp.Compiler.Service.dll).

**Where the 33 GB is.** All of it is generated, and all of it is ignored:
- .cache: 12 GB (b store 8.3G, storage-test 3.7G, wave 172M, J-*/mbench/smp test outputs)
- fakegpu/runs: 16 GB
- fakegpu/qemu: 1.2 GB (src 667M, prefixes 399M, dl 136M)
- fakehid/runs: 383 MB
- images and EFI: ~190 MB
- fakegpu/native, Native/bin/obj, igt/out

Source to be committed: 571 new files, ~12 MB without the 3 big reference blobs below.

**Ambiguous: >5 MB or needs a decision**
| file | size | note | recommendation |
|---|---|---|---|
| fakegpu/harness/reference/linux_i915.jsonl | 43 MB (xz 1.3 MB) | Linux i915 reference trace, used by tracediff.py by hand, no test reads it; recapture takes 3×122 s | commit as `.jsonl.xz` (and teach tracediff to read xz) or leave it ignored. **Ask.** |
| fakegpu/harness/reference/dma/ggtt_pages.bin | 9.8 MB (xz 0.7 MB) | DMA snapshot of the same run | commit raw (zlib packs it small) or xz. **Ask.** |
| fakegpu/harness/reference/dma/scanout_A1.bin | 3.1 MB | same | commit |
| fakegpu/igt/out/ | 57 MB | IGT plus Ubuntu shared libs (third-party binaries) | ignore (reproducible) |
| os/esp/EFI/BOOT/BOOTX64.EFI, *.img, boot.img | 18 MB / 33-35 MB each | build output / disk images | ignore |
| user/hello.elf | small | built by user/build-hello.sh; os/user_blobs.fs (committed) is generated from it | ignore |
| tools/wave/`submit <track> <overlay\|-> …` | 114 B | stray file from a shell mishap | delete (asked R) |
| .cache/wave/{xfail-approvals.txt,known-fail.json,known-owner.txt} | small | wave policy state | asked R whether to version |

No secrets were found. The firmware blobs are all in generated trees (the QEMU prefix's ROMs), so none get committed.

## 4. Commit plan for the current fsc working tree

`trackZ/commit_series.sh REPO GITIGNORE` uses pathspecs, not file lists, so it works on whatever
the tree looks like at run time. It touches only the index and .git, plus writing .gitignore.
Dry run on the clone (snapshot taken at 01:50):

| # | commit | files |
|---|---|---|
| 1 | Add a real .gitignore; stop tracking bin/ and obj/ build output | 68 |
| 2 | Compiler: crypto assembler, no-alloc checker, codegen and GC fixes (root *.fs, fsc.fsproj, test_*.fsx, fuzz_join.py) | 49 |
| 3 | OS: drivers, ACPI, storage, display, ring-3 procs and build lists (os/, user/, OS scripts) | 85 |
| 4 | fakegpu: emulated Intel Gen12 GPU (+ Python vfio-user backend/probe scripts, docs/fake_gpu_qemu.md, intel_roadmap.md) | 224 |
| 5-8 | fakenic / fakehid / fakeusb / fakewifi (one each) | 42/39/35/53 |
| 9 | harness: multi, acpi, cryptotest, noalloc, fsc | 77 |
| 10 | tools: b and w | 5 |
| 11 | Docs: REVIEW_NOTES.md | 1 |
| 12 | Merge branch 'amd' | 8 |
| 13 | Import ../gpu with history into gpu/ (10 commits under it) | 179 |
| 14 | Repoint ../gpu consumers (set from G4 + R + Core fsproj) | ~5 |

Nothing is left over after commit 11.

**Untracked top-level entries:**
- Commit: CryptoAes/Asm/Chacha/Hash.fs, NoAllocCheck.fs, test_*.fsx (23 new), fuzz_join.py,
  REVIEW_NOTES.md, docs/*, fakegpu/ fakehid/ fakenic/ fakeusb/ fakewifi/, harness/, scripts/,
  tools/, user/ (minus hello.elf), and new os/*.fs, os/files.txt, os/run-*.sh, os/gen_font.py,
  os/esp/startup.nsh.
- Ignore: __pycache__/, boot.img, os/*.img, os/esp/EFI, os/esp/NvVars, fakegpu/igt/out,
  fakegpu/qemu/prefix, .cache/.
- Ask: the 3 reference blobs above.

**Ongoing (open question):** waves land into the working tree without committing, so the tree
goes dirty again after every wave. Suggestion: R makes the wave daemon commit each landed wave as
one commit, with the landed set descs as the message. That keeps "commit everything" true from
then on.

## 5. Organization

**(a) Additive, no moves of existing paths. Safe now, between two waves:**
- commits 1-14 above
- gpu/ at the top level
- `EnableDefaultItems=false` in fsc.fsproj (K). Today the root project's default globs walk the
  whole 33 GB tree. They already embed a stray resource from
  `fakegpu/native/meson/test_cases/csharp/…/TestRes.resx` into fsc.dll (see
  obj/Debug/net10.0/fsc.fakegpu.native.meson…TestRes.resources).
- fakegpu/Core/Tests/Tests.fs:1928 hardcodes `/home/dave/Dev/fsc/…`; make it root-relative (B).
  fakegpu/harness/accept_modeset.sh and fakewifi/Mt7922/harness/run_mt7922.sh have one absolute
  path each.

**(b) Path moves.** These need a coordinated flip: all tracks rebase, R updates w/b, K updates build paths.
- **Recommended: compiler/ only.** Root *.fs + fsc.fsproj → compiler/, test_*.fsx →
  compiler/tests/, fuzz_join.py → compiler/tools/.
  - compiler/fsc.fsproj sets `BaseOutputPath=../bin/` and `BaseIntermediateOutputPath=../obj/`,
    so `bin/Debug/net10.0/fsc[.dll]` stays where 9 scripts and every agent expect it.
  - Remaining consumers (~10 spots): b (`fsc_inputs`, lines 162/1109, README), w
    (`root_file_tracked`, README), fakegpu/harness/check_all.sh:124-125 (copies root *.fs),
    scripts/run_fake_gpu_{vfio_user,ivshmem}.sh (`dotnet run --project fsc.fsproj`), memory
    notes (dotnet run line).
  - Rebase impact: of 12 pending sets, only C touches root files (Crypto.fs, CryptoEc.fs,
    Main.fs, fsc.fsproj, test_crypto_host.fsx). Pending diffs are -p1, so a prefix map in w
    (`X.fs` → `compiler/X.fs` for top-level *.fs, fsproj, test_*.fsx) rebases them
    mechanically (asked R). Track overlays that mirror root *.fs need `w rebase` plus the same
    map: K, C, M.
- **Not recommended now: fake*/ → models/.**
  - fakegpu/ alone has 345 path refs in 82 files; the other models ~120 more.
  - w scope keys on `fake*`, b component names, absolute symlinks into .cache/b, 16 GB of runs/
    with embedded paths, 9 of 12 pending sets.
  - High churn for cosmetic value. Revisit when the waves wind down.
- scripts/ AMD files → scripts/amd/: optional, small (no consumers except each other). Defer
  together with the compiler flip.

## 6. Execution procedure for the shared tree (after approval)

Preparation, entirely in scratch: refresh the clone, re-run the dry run against the current
tree, and rebuild the gpu import (../gpu is frozen, so it's identical).

1. Ask R to hold the daemon after the current wave finishes (no wave running, queue frozen).
   All git steps run under `tools/wave/w guard --nowait -- …`.
2. In /home/dave/Dev/fsc:
   `bash trackZ/commit_series.sh /home/dave/Dev/fsc trackZ/gitignore.proposed`
   (index-only, plus .gitignore; no working-tree rewrites).
3. `git fetch trackZ/gpu-import main:gpu-import`. Then `bash trackZ/merge_amd.sh /home/dave/Dev/fsc amd`
   and `git merge --allow-unrelated-histories --no-ff gpu-import`.
   - To avoid transient conflict markers in shared scripts, do both merges in the clone (based on
     the commits from step 2, fetched over) and then `git merge --ff-only` them into the shared
     tree. That writes only the 7 changed/added scripts/docs files and the new gpu/ tree.
   - Delete the `gpu-import` branch afterwards.
4. Land the repoint set: FakeGpu.Core.fsproj ref (Z), gpu_pin.sh/regen.sh (G4), b/w gpu/ scope
   (R), fsc.fsproj EnableDefaultItems (K, optional). Commit.
5. Verify:
   - `tools/build/dn build fsc.fsproj -nodeReuse:false`
   - `tools/build/b build efi`
   - `tools/build/dn test fakegpu/Core/Tests` (builds against in-repo gpu/)
   - `B_STRICT=1 tools/build/b path fakegpu-native`, or whatever R names the component
   - `scripts/gkpgen/regen.sh` (G4, after its set)
   - `tools/wave/w selftest Z - --test 'true'` and a trivial set
   - `git status` clean apart from ignored files
6. R re-baselines w if needed and resumes the daemon. Notify all tracks: "repo now committed;
   gpu/ in-repo (no ../gpu); no path moves".
7. Later, optional and separate approval: the compiler/ flip (5b) between two waves, same
   pattern: R pauses, K/R land the move set plus the w path map, all tracks `w rebase`.

**Rollback:** each step is a commit on master; `git reset --soft` to the pre-step HEAD restores
it (working-tree files are unaffected except by step 3's ff-merge, which `git checkout` reverts).

## Open questions for the user (via main)
1. The 3 reference blobs (43 MB jsonl, 9.8 MB and 3.1 MB DMA dumps): commit (xz-compressed?) or
   keep out of git?
2. Should waves auto-commit from now on (one commit per landed wave)?
3. Do the compiler/ move (5b) now, later, or never? Should fake*/ ever move into models/?
4. ../gpu and ../fsc-amd stay untouched. Should they eventually be archived or deleted (the user's call)?

## Verification so far
- Dry run of commits 1-13 on the clone: every step succeeds, with no leftovers and no conflicts beyond the scripted ones.
- Fingerprint of the in-repo gpu/ equals ../gpu (64fc5cb5…).
- Clean-clone builds of fsc.fsproj and fakegpu/Core against the in-repo gpu/: see the report
  to main (running under b slot).
