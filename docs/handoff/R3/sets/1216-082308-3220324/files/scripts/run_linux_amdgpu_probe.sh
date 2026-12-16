#!/usr/bin/env bash
# Convenience wrapper: runs the best-known-good Linux amdgpu vfio-user probe
# and then evaluates Linux-side success via check_amdgpu_probe_success.sh.
#
# Exit 0 if Linux amdgpu init reached `[drm] Initialized amdgpu ...`,
# regardless of whether the backend fake-framebuffer flush proof fired.
#
# Any env vars set before invocation override the defaults below.

set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

# Defaults pulled verbatim from docs/fake_gpu_qemu.md "Best AMD probe command"
export SHARED_MEMORY="${SHARED_MEMORY:-1}"
export DRIVER="${DRIVER:-amdgpu}"
export VENDOR="${VENDOR:-0x1002}"
export DEVICE="${DEVICE:-0x67DF}"
export CLASS="${CLASS:-0x038000}"
export MODULE_ARGS="${MODULE_ARGS:-dc=0 emu_mode=1 virtual_display=0000:00:02.0,1 rebar=0 ip_block_mask=0x5f}"
export BAR2_SIZE="${BAR2_SIZE:-0x200000}"
export BAR5_SIZE="${BAR5_SIZE:-0x40000}"
export MAKE_AMD_ATOM_ROM="${MAKE_AMD_ATOM_ROM:-1}"
export COPY_FIRMWARE="${COPY_FIRMWARE:-1}"
export FIRMWARE_FILTER="${FIRMWARE_FILTER:-^amdgpu/polaris10_}"
export AMDGPU_POLARIS_SHIM="${AMDGPU_POLARIS_SHIM:-1}"
export AMDGPU_VRAM_MB="${AMDGPU_VRAM_MB:-256}"
# Auto-size BAR0 to cover VRAM (kernel places GART table at vram_top - 512KB
# and reads PTEs from there via BAR0). Backend also rounds up internally.
if [[ -z "${BAR0_SIZE:-}" ]]; then
    export BAR0_SIZE=$(printf "0x%x" $((AMDGPU_VRAM_MB * 1024 * 1024)))
fi
export PCI_MSI_CAP="${PCI_MSI_CAP:-1}"
export IRQ_MSI_COUNT="${IRQ_MSI_COUNT:-1}"
export TRACE_LIMIT="${TRACE_LIMIT:-0}"
export TIMEOUT="${TIMEOUT:-75}"
source "$(dirname "${BASH_SOURCE[0]}")/../scripts/timescale.sh" && ts_scale TIMEOUT   # load factor (b run B_TIME_SCALE)
# Userspace ioctl probe — set 0 to skip
export AMDGPU_PROBE="${AMDGPU_PROBE:-1}"
# Worktree-isolated /tmp paths so parallel agents in sibling worktrees don't
# clobber each other's socket/log/proof files.
export PATH_PREFIX="${PATH_PREFIX:-fsc-amd-linux-gpu}"

# Don't abort if the probe script returns non-zero — the proof-file mismatch
# (FAIL saw_flush=False) is exactly what this wrapper exists to ignore.
bash "$ROOT/scripts/probe_linux_gpu_vfio_user.sh" || true

bash "$ROOT/scripts/check_amdgpu_probe_success.sh"
