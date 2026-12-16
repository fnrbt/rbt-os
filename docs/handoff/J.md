# Track J: display / GPU proc / compositor (and their int32 rbt port)

## What J owns
- os/: font.fs (+ gen_font.py), gfx.fs, gpu_drv.fs, gpu_virtio.fs, gpu_disp.fs, gpu_amd.fs, gpu_comp.fs,
  gpu_main.fs, comp_proto.fs (+ gen_comp_proto.py), ps2_mouse.fs (C1), os/run-desktop.sh.
- scripts/: test_compositor.sh, test_os_desktop.sh, test_os_windows.sh (C1), qmp_drive.py, screen_text.py,
  run_fake_gpu_vfio_user.sh, run_fake_gpu_ivshmem.sh, test_ivshmem_roles.sh (new, set 3).
- fakegpu/harness/: accept_os.sh, scanout_png.py, goldens os_compositor_*, os_desktop_*, os_windows_*.
  The rest of fakegpu/ belongs to other tracks.
- Split agreed 12-16 with J2: J2 owns intel_*, gpu_out.fs, gpu_intel.fs (incl. the DG2 bind). gpu_bo/gt_* are J3.
  kernel.fs/ap.fs/base.fs/proc.fs are L/RB7: J edits only GPU lines there, and only with the owner's OK.

## Landed today
Nothing of J's landed on 12-16. (Earlier: J/1214-213611-2444705, J/1214-231639-3808800 = set A.)

## Pending sets (R exports them)
- J/1215-212436-2682354  J-proto: os/comp_proto.fs protocol v1. 1 claim.
- JB/1216-060025-2822743  set B, the GPU proc owns the display. --after L,J2,J2b,J2c,J2d,J. 7 claims.
  Resubmitted 06:00 with the short QMP socket fix. It owns known baseline failure keep:J:0: the old test
  hard-codes `[BUF] live=2`, which is now 12 because of other procs' bufs; JB's relaxed check fixes it.
  Renew with `w known renew keep:J:0` if JB takes more than 48 h.
- Ji/1216-060748-3104391  int32 port set 1 (gpu_virtio, gpu_amd). --after RC,JB. STALE: it will not
  compile after RC.22 (the int<bytes> flag day). Replace it with overlay set 1 (below).

## Unsubmitted work: handoff/J/overlay/ (see overlay/NOTES.txt for state, chain and how to submit each)
1. Ji --replace = int32 port sets 1+2 + gfx rt_str switch, retyped for RC.22. Builds. Selftest killed at
   wind-down (compositor claim MATCHed; desktop claim stalled). --after RC.22,JB.
2. Ji.3 (gpu_comp/gpu_main int32 port). Builds with 1. --next after 1.
3. Jv ivshmem probe fix (coordinator ruling). Builds against the RC.29 draft. New claim test_ivshmem_roles.sh,
   not yet run. --after RC.29,Ji.
4. C1 (protocol v1, windows, PS/2 mouse, E's capture API). Tested PASS on an old chain. --after JB,L,LU,M3,P,T.
   Blocked on L's new LU id.
5. C1's int32 port of gpu_comp/gpu_main (not yet retyped for RC.22).
6. gpuFb flip (pre-RC.22, waits on J2's J2f.5 replacement).
7. comp_proto RawOverlay attributes (after C1 and RC.4).

## Open bugs / findings
1. Selftest queue times past 1 h. Claims were killed at the 1 h claim limit while still queued
   (seen by J2, reported to R); R moved claims to `b run --timeout 3600`, which counts only running time.
   Never wrap VM runs in an outer wall-clock `timeout` (coordinator rule). Never kill only a `timeout`
   wrapper of a harness-run shell: the harness takes down the whole process group (I lost a selftest that way).
2. QMP UNIX socket path limit (107 bytes) under pin/selftest roots: fixed in JB/C1 scripts by moving to
   $HOME/.cache/fsc-qmp when the path is too long. R's central fix: B_SOCK_DIR / `sock_dir DIR` in
   scripts/hostfiles.sh (set R5/1216-101850-1629375). TODO: switch test_os_desktop.sh and test_os_windows.sh
   to `"$(sock_dir "$W")"/qmp.sock` in a set --after R5, and drop the fallback.
3. Struct int fields load zero-extended under fsc: the C1 client saw 4294967294 for -2, and CAPTEST failed.
   Fixed in C1 with gpuS32 (inputS32) on m.X/m.Y, p.Rc and cr.Cid. Watch for the same in any new
   [<Struct>] int field that can be negative.
4. The ivshmem fake-GPU probe used to map every 1AF4:1110 BAR2 uncached and leave it mapped (E's encoder BAR
   among them). Fixed by set 3. E's encoder region carries magic "FSCQENC1" (u32 0x51435346 at offset 0);
   the fake GPU's is "FSGP" (0x46534750). QEMU 10.2.1 has no x-pci-sub-vendor-id on ivshmem-plain.
5. Older findings (from the 12-15 handoff, still true): GPU-proc starvation without L's scheduler set is
   why B goes --after L; "WOPCM/GT wedged" in Linux reverse checks came from the stale published
   libfakegpu_model.so (use B_SO=source).

## Next steps, in order
1. Rerun the selftest of overlay set 1 (Ji --replace, --after RC.22,JB, claims test_os_desktop + test_compositor).
   If test_os_desktop stalls again, look at its claim log under .cache/wave/waves/selftest-Ji-*/selftest/.
   Submit with --replace from a FRESH copy of the overlay dir (a dir that a selftest used records a base).
   Send the id to J2 (J2's J2f.5 replacement chains --after ...,Ji).
2. Selftest set 2 (Ji.3) under another track name with --after Ji, then `w submit Ji <dir> --next`.
3. When RC.29 is queued: selftest set 3 with claim test_ivshmem_roles.sh --after RC.29,Ji; submit; tell E.
4. Stride units follow-up (main ruling: the `(expr * 1<bytes>)` call-site casts are flag-day only).
   Agreed with J2 (option A): J types `gpuFbStride : int<bytes>` at the source, including gpu_intel.fs:1973
   `gpuFbStride <- intelDrawStride () * 1<bytes>`, makes span/blit offset and stride params int<bytes>,
   and removes the casts. J2's units set after it types intelDrawStride and the intel strides.
5. gpuBootMap* drop: after J2's J2f.5 replacement (it carries J2's switch of intelUefiMemType to
   RB7.9's bootMemDescCount/Type/Phys/Pages), delete gpuBootMapBase/Count/DescSize (gpu_drv.fs) and
   their setter (gpu_main.fs). J2 sends the id.
6. C1: when L delivers the new LU id, rebase 4-C1 (3-way, see NOTES), apply 5's port + RC.22 retype, selftest,
   submit --after JB,L,LU,M3,P,T. Claims test_os_windows.sh + test_compositor.sh. Tell E the id.
7. Flip set (6): rebase onto 1+2, retype, --after J2f.5 replacement. The ap.fs:833 hunk was agreed with RB7.
8. RawOverlay comp_proto (7): --after C1, RC.4.
9. QMP sockets to sock_dir (bug 2).
10. Later: line-atomic logging belongs to Z now; DG2 bind belongs to J2 (launcher diff handed over).

## Rulings to keep
- Port DONE = hw lint 0 + no certain/likely --int32-report rows + register blocks/DMA/time via the layer +
  no runtime knowledge outside rt.fs/stubs.fs + units on every dimensioned number.
  An int->int64 widening alone is rejected. Don't invent local helpers (LAYER_NOTICE); ask RC instead.
- Layer value types (KPtr, PAddr, MmioBase, Bar, Bdf, DmaBuf, BufH) are opaque: use only their functions,
  and never +/- on unit values (kAdd/kAddL/kDiff).
- String text only through rt_str (strByteLen/strByteAt/strCopyBytes), never objAddr+16 or the header.
- Boot memory map only through rt_boot (bootMemDescCount/Type/Phys/Pages/Attr), never ctxRead64 ctxMemoryMap*.
  Interim `int (ctxRead64 ..) // RC-RT` in gpu_main.fs until step 5.
- ivshmem roles are identified by the magic at offset 0 of BAR2, never by size. Map through
  barWithMappingMem (released on mismatch). No PTE bits by hand.
- ARCHITECTURE: processes interact only by messages on rings plus refcounted buf handles. No calls into
  another process's closures. No proc-heap pointers in module mutables.
- Heap: GC heaps hold data structures only. Bulk data goes in out-of-heap refcounted bufs; avoid per-call
  array literals (hoist them to module level).
- Build only via tools/build/b (b path efi / b slot / b run); no bare dotnet. VM runs via `b run --timeout N`,
  never an outer wall-clock timeout. QEMU headless only, never DISPLAY=:1. Never /tmp.
- Wave: --replace to swap a pending set; --next for a follow-up; selftest a follow-up under another track name;
  submit needs a PASSing selftest of the same set; deleting other tracks' lines needs "REMOVES <track>:..."
  in --desc.

## External inputs
- None of J's own: no firmware or downloads. Tests use stock qemu-system-x86_64 (10.2.1 here) + OVMF_CODE_4M.fd
  via scripts/hostfiles.sh, and the fakegpu model .so pinned by tools/build/b (B_SO=source).
- Linux reverse check (fakegpu harness): GuC/HuC/DMC from the host linux-firmware via the harness.
- rbt meter: tools/rbtcov/runall.sh pin . OUT --prelude os/rbt_prelude.fs --define ADDR64 (from RB6). Run it in
  a scratch tree with B_RBT_DIR=<path to ../rbt-compiler> (it git-archives the pinned commit from there)
  inside `b slot`.
- No rbt-compiler commits by J (nothing to record).

## Handoff files (handoff/J/)
- overlay/: the 7 unsubmitted sets (repo-relative), NOTES.txt, DESC.txt for sets 1 and 3.
- specs/: COMP_CLIENT_API.txt (protocol v1 = comp_proto.fs), CAPTURE_PROTO.txt (E), GT_COMP_API.txt (J3),
  G4_KERNEL_ABI.txt.
- tools/: gen_comp_proto.py; compose_chain.py (baseline + pending chain -> tree; `DEST AFTER,.. PREFIX..`,
  sets exec bits); mk_c1_overlay.sh (C1 3-way rebase); qemu-kvm.sh (QEMU wrapper adding -enable-kvm -cpu host,
  for B_KVM=1 local runs); jsync/jrun/jcomp (older helpers). Paths in them are this host's.
