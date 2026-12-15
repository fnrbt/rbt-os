# Handoff and continuation index (wind-down 2026-12-15)

Master is the wave-7 baseline (bb5b678) plus Z's repo consolidation (compiler/ move, in-repo gpu/),
tools commits and this directory. Nothing below is applied to the live tree: unlanded work lives here.

Fresh clone on a new host: start with [docs/BOOTSTRAP.md](../BOOTSTRAP.md) (layout, what is gitignored and why, rebuild steps, external inputs).

## Layout

- `<TRACK>.md`: the track's handoff (ownership, landed sets, open bugs, next steps, external inputs).
- `<TRACK>/overlay/`: unsubmitted work at repo-relative paths, with `NOTES.txt` (state, baseline).
- `<TRACK>/sets/<set-id>/`: an unlanded wave set exactly as queued: `files/` (the set's version of each changed file),
  `changes.diff` (against its base baseline), `SET.md` (description, `--after` chain, claims, last gate/selftest result).
  Resubmit with `tools/wave/w submit <TRACK> <dir>/files --desc ... --test ...` (or `w rebase` first), keeping the `--after` chain.
- `main/`: the coordinator's notes, the common brief, the wave protocol and the agent memory.
- `../BOOTSTRAP.md`: fresh-clone/rebuild guide (Z).
- `../../tools/wave/state/`: wave registries (known failures/owners, permanent claims, history).

## Per track

| Track | Status | Pending sets (landing order, `--after`) | Unsubmitted overlay | Next step |
|---|---|---|---|---|
| A | handoff written | `1215-032733-2163513` after Q3 | yes | 1. Confirm that Q3 and then A/1215-032733 land. If A is deferred because Q3 failed, resubmit after Q's fix. |
| B | handoff written | - | yes | 1. Build and run core tests on bb5b678 + B4 + the overlay. Expect about 764 tests, all passing. |
| B4 | see B.md | `1215-022908-1604448` | - | see B.md |
| BT | handoff written | - | yes | 1. Finish Controller.fs (the LE part above). Add `FakeBt.Core.fsproj` (net10.0, IsAotCompatible, InvariantGlobalization). |
| C | handoff written | - | - | 1. Lower error for first-class use of crypto stubs (K's nit). |
| E | handoff written | - | yes | 1. Rebuild EFI from E-dev.files.list (tools/build/b path efi --files ...); run harness/h264/enc_host.sh (expect recon == decoder for all 24 frames) an |
| G1 | handoff written | `1215-025800-1853539` | yes | 1. Land the pending G1 set (re-selftest on the current baseline if R requires it). |
| G2 | handoff written | - | yes | 1. Test the overlay: |
| G3 | handoff written | - | yes | 1. Rebase the overlay on the current baseline, build coretests (`b build coretests`) and run them. Submit as a G3 set with the claims above, without t |
| G4 | handoff written | `1215-033110-2223184` after J3c | yes | 1. After G4/1215-033110 lands: `w rebase` the overlay, compile it with fsc, run `scripts/test_os_gk.sh adl-s` and `adl-p` (expect 96 passes), run rege |
| G5 | handoff written | - | yes | 1. Apply the overlay to a scratch tree on the current baseline, then build coretests and fix any |
| G6 | handoff written | - | yes | 1. Apply the overlay onto the new baseline (3-way). Run the core tests (`B_ROOT=<tree> b build coretests`, then `b slot -- dotnet <dll>`). Run the pro |
| G7 | handoff written | - | yes | 1. Merge the overlay onto the current baseline. Build the .so with `B_SO=source`; it needs gpu/src in the tree. |
| H | handoff written | `1215-022617-1571547` after L | yes | 1. Build `overlay_set2`: |
| I | handoff written | `1215-033317-2239686` after N2 | yes | 1. Model side, judged by Linux: land the Summary counters (overlay); add guest |
| J | handoff written | - | yes | 1. Rebase the overlay onto the current baseline: 3-way merge kernel.fs/ap.fs/files.txt. Rebuild: |
| J2 | handoff written | `1215-015747-1303026` | yes | 1. (Done: the J2c 6-row selftest is 6/6 PASS.) Watch J2 -> J2b -> J2c land. On a conflict, use `w rebase` and resubmit with the same claims. |
| J2b | see J2.md | `1215-020643-1418019` after J2 | - | see J2.md |
| J2c | see J2.md | `1215-030701-1904513` after J2b | - | see J2.md |
| J3 | handoff written | - | yes | 1. Build and test the GuC backend. |
| J3c | see J3.md | `1215-022604-1568734` | - | see J3.md |
| K | handoff written | - | yes | 1. Rebuild with handoff/K/overlay on the current tree. Run: |
| Kdoc | see K.md | `1215-032717-2162364` | - | see K.md |
| L | handoff written | `1215-033249-2237340` | yes | 1. Let the next wave gate L, LU, LX and LM. |
| LM | see L.md | `1215-033250-2237416` after LX,LU | - | see L.md |
| LU | see L.md | `1215-032842-2181135` after L | - | see L.md |
| LX | see L.md | `1215-032758-2171889` after L | - | see L.md |
| M | handoff written | - | yes | 1. Build + run M3: assemble repo os/ + overlay, `bash scripts/mbench_check.sh` (env as in NOTES.txt); fix compile |
| M2 | see M.md | `1215-015142-1221337` after M | - | see M.md |
| N2 | handoff written | `1215-015455-1269106` | yes | 1. After set 2 lands: apply the overlay (3-way), build the OS EFI, run the three claims in NOTES.txt; fix the |
| P | handoff written | `1215-010625-745891` (NOT QUEUED) | yes | 1. Rebase the overlay onto the current baseline (merge the os/files.txt line with any newer |
| Q | handoff written | - | yes | 1. Watch Q3 in the wave. If it's rejected, fix it and resubmit (A's set is chained). |
| Q3 | see Q.md | `1215-032001-2021150` after Q2 | - | see Q.md |
| T | handoff written | - | yes | 1. ELAN second touchpad (two-devices rule; ELAN chosen over RMI4/SMBus as cleaner): |
| U4 | no .md | `1215-031741-1983637` after V3,V4 | - | (no handoff .md) |
| V | handoff written | - | yes | 1. Watch V3 and V4 land. If V3 is rejected again, check that no other set deleted the files.txt entries or the hook (J3b did it before). |
| V3 | see V.md | `1215-020347-1389550` | - | see V.md |
| V4 | see V.md | `1215-021234-1459109` after M2,V3 | - | see V.md |
| W | handoff written | - | yes | 1. After the shared QEMU prefix is rebuilt (Q/Z), run `bash fakeusb/harness/wave_test.sh`. It must run the oracle legs (c270 iso, b751 iso incl. IR, c |
| WF | handoff written | - | yes | 1. Rebase onto the landed tree (N2 set 2 + set 5, V fwsvc, L).  Add os/wifi.fs to os/files.txt after netsvc. |
| X | handoff written | `1215-020734-1427076` | yes | 1. Build `handoff/X/overlay/fakewifi/Native` with `tools/build/dn publish -c Release -r linux-x64 -o out -nodeReuse:false`, then fix any compile error |
| X2 | handoff written | `1215-032112-2044456` after X | yes | 1. Fix bug 1 (answer legacy cid 0x06, correct the ROM/RAM wording). Rerun `TESTS="probe up wowlan" MODEL_ARGS=--verbose`. Expect in model.log: |
| Z | handoff written | - | - | 1. R commits tools/build/b and tools/wave/w, then docs/BOOTSTRAP.md, and enables per-wave commits. |

## Global landing order

Land through the wave (`tools/wave/w resume`; the daemon was held at wind-down). Chains:

1. **L first** (scheduler/ring-3; L/1215-033249), then LU -> LM, LX, and H (after L).
2. **N2 set 2 -> I -> N2 set 5 -> H / WF** (network stack; WF needs N2 2+5, V fwsvc and L).
3. **J3c -> G4 -> J C2** (GT compute: J3c, then G4's kernels 1-7, then J's compositor C2).
4. **Q2 -> Q3 -> A** (Q2 landed in wave 7; Q3 then A).
5. **X -> X2** (wifi models).
6. **M2 -> V3 / V4 -> U4** (procs, storage, USB).
7. J2 -> J2b -> J2c (display); J2d must be resubmitted (see below). Independent: P, B4, G1, Kdoc, Q3.

## Open blockers / notes

- **Post-flip verify (Z) is incomplete**: compiler/ build OK, OS EFI byte-identical between the old-layout and new fsc, `b build efi` OK. NOT run: Core tests, `harness/fsc/repro.sh`, noalloc negative tests, `w selftest` -- run them first on the new host.
- **chain_rebase duplicate-block bug: FIXED in c4a08e3** (`w unittest` covers it). J2d must be resubmitted on the new w;
  its workaround (keeping chain lines verbatim) is no longer needed.
- **L**: ring-3 iretq #GP under KVM `-cpu host` (os-kvm-smp1/smp4 known failures, owner L); L's set fixes it once its own claims L:2/L:3 pass.
- **multi-pc** fails on the baseline too (pre-existing, not blocking).
- **P** was rejected on its own claim P:1 (set captured under P/sets).
- **LM** was captured with conflicts against its chain (os/user_blobs.fs, os/usermode.fs): see its SET.md; rebase after L/LU land.
- **W** needs the shared QEMU prefix rebuilt (Q/Z) before its oracle legs run.
- **dGPU scanout** (J2/J3/G6): LMEM allocator + CPU-visible scanout fb still missing for DG2 takeover.
- Every verdict-bearing run must go through `tools/build/b` / `w selftest`: b now kills runs that load an unpinned model .so or fsc-built QEMU
  (LOADED MISMATCH; `B_LOADCHECK=warn` for deliberate A/B) and warns on a stale published model.
- The landed G5 claim was repointed to `fakegpu/harness/linux_verdict_allow_hang_test.sh` (its scratchpad script won't exist on a new host); no other
  landed claim, known failure or check_all item referenced a path outside the repo.
- Not exported as branches: the work is all here on master (the temporary local `wip/*` branches were deleted).
