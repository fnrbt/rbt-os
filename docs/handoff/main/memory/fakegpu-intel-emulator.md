---
name: fakegpu-intel-emulator
description: State of the in-QEMU Intel GPU emulator (fakegpu/) and the fsc Intel takeover driver as of 2026-12-14
metadata:
  node_type: memory
  type: project
  originSessionId: 41392710-c308-4c7b-8992-b85d953b8361
  modified: 2026-12-15T00:09:27.604Z
---

Built 2026-12-14 (all uncommitted at the time), see [[feedback-emulator-fidelity]]:
- `fakegpu/Core` — F# Intel ADL-S (8086:4680) display model; Linux i915 (kernel 7.0.0-48) strict verdict PASS. Has `--seed-state`/`--dump-state` (firmware-handoff seed: `fakegpu/harness/reference/seed_gop_1024x768.json`).
- `fakegpu/Native` — NativeAOT .so with C ABI (`fakegpu_model.h`); `fakegpu/qemu` — QEMU 11.1.4 from source + `fsc-intel-gpu` device that dlopens it. Primary path.
- `fakegpu/Vfu` (libvfio-user, patched for QEMU 10.2 bugs) is the legacy fallback.
- `fakegpu/regs/intel_regs.fs` shared by OS driver and checks; `fakegpu/harness` — `BACKEND_MODE=inqemu fakegpu/harness/accept_linux.sh`, strict `linux_verdict.py`; deterministic with `REPRODUCIBLE_INITRD=1 QEMU_RTC=base=2026-01-01T00:00:00,clock=vm ICOUNT=shift=1,sleep=off`.
- `os/gpu_intel.fs` takeover driver works on the seed; Linux fastsets cleanly from the state it leaves. Test via `scripts/run_fake_gpu_vfio_user.sh` (BACKEND_MODE=inqemu, SEED_STATE, DUMP_STATE).
- No /dev/kvm for user → all runs are TCG.

**Why:** path to supporting Intel graphics in the OS with Linux as black-box oracle.
**How to apply:** next steps were MSI interrupts for flips, cache flush/WC for real HW, stolen memory in model; known bug: usermode.fs ring-3 syscall kernel stack is 1 page and overflows (corrupted fb rows).
