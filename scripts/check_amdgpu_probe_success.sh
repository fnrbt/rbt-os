#!/usr/bin/env bash
# Post-hoc success analyzer for the Linux amdgpu vfio-user probe.
#
# The vfio-user backend's PASS criterion is the fsc fake-GPU MMIO flush, which
# Linux amdgpu does not emit. This script reads the kernel log captured by
# probe_linux_gpu_vfio_user.sh and decides whether amdgpu Linux init actually
# succeeded, independent of the backend's framebuffer-flush proof.
#
# Usage:
#   scripts/check_amdgpu_probe_success.sh [qemu-log] [proof-out]
# Or via env: QEMU_LOG, PROOF, REQUIRE_FB0=1, QUIET=1
#
# Exits 0 on amdgpu init success, 1 on failure.

set -euo pipefail

PATH_PREFIX="${PATH_PREFIX:-fsc-linux-gpu}"
QEMU_LOG="${1:-${QEMU_LOG:-/tmp/${PATH_PREFIX}-qemu.log}}"
PROOF="${2:-${PROOF:-/tmp/${PATH_PREFIX}-amdgpu.proof}}"
REQUIRE_FB0="${REQUIRE_FB0:-0}"
QUIET="${QUIET:-0}"

if [[ ! -r "$QEMU_LOG" ]]; then
    echo "[check-amdgpu] missing log: $QEMU_LOG" >&2
    exit 2
fi

# A line of the form "[drm] Initialized amdgpu <ver> for <pci> on minor <N>" is
# emitted by drm_dev_register() after every IP-block init succeeds. That single
# line is the unambiguous "Linux amdgpu came up" signal.
init_line="$(grep -m1 -E '\[drm\] Initialized amdgpu ' "$QEMU_LOG" || true)"

fb0_line="$(grep -m1 -E 'amdgpudrmfb frame buffer device' "$QEMU_LOG" || true)"
fb0_node="$(grep -m1 -E '/dev/fb0' "$QEMU_LOG" || true)"

# Polaris IP blocks we expect to see initialize. Pulled from kernel log of the
# best-known-good probe (ip_block_mask=0x5f: vi_common, gmc_v8_0, tonga_ih,
# gfx_v8_0, sdma_v3_0, amdgpu_vkms).
declare -a IP_BLOCKS=(vi_common gmc_v8_0 tonga_ih gfx_v8_0 sdma_v3_0 amdgpu_vkms)
missing_ip=()
for ip in "${IP_BLOCKS[@]}"; do
    if ! grep -qE "detected ip block number .* <${ip}>" "$QEMU_LOG"; then
        missing_ip+=("$ip")
    fi
done

# Hard-fail markers. These are real init faults distinct from the timeout-driven
# SIGTERM shutdown trace (which always lands inside gfx_v8_0_set_safe_mode after
# `terminating on signal 15`). We anchor failures to events *before* termination.
term_line_no="$(grep -nE 'terminating on signal' "$QEMU_LOG" | head -1 | cut -d: -f1 || true)"
if [[ -z "${term_line_no:-}" ]]; then
    term_line_no=$(wc -l <"$QEMU_LOG")
fi

before_term() {
    head -n "$term_line_no" "$QEMU_LOG"
}

fail_oops="$(before_term | grep -m1 -E 'Oops:|kernel BUG at|Unable to handle kernel|general protection fault' || true)"
fail_atombios="$(before_term | grep -m1 -E 'amdgpu: ATOMBIOS not found|VBIOS signature incorrect' || true)"
fail_firmware="$(before_term | grep -m1 -E 'amdgpu_ucode_request.*failed|Direct firmware load.*failed' || true)"
fail_ring="$(before_term | grep -m1 -E 'amdgpu_ring_test_helper.*failed|ring .* test failed' || true)"

# Decision
pass=0
reason=""

if [[ -n "$init_line" ]]; then
    if [[ "$REQUIRE_FB0" = "1" && -z "$fb0_line" ]]; then
        reason="amdgpu init line present but no amdgpudrmfb (REQUIRE_FB0=1)"
    elif [[ -n "$fail_oops" ]]; then
        reason="kernel Oops/BUG before timeout: $fail_oops"
    elif [[ -n "$fail_atombios" ]]; then
        reason="ATOMBIOS/VBIOS load failure: $fail_atombios"
    elif [[ -n "$fail_firmware" ]]; then
        reason="firmware load failure: $fail_firmware"
    elif [[ -n "$fail_ring" ]]; then
        reason="ring test failure: $fail_ring"
    elif [[ "${#missing_ip[@]}" -gt 0 ]]; then
        # We saw drm_dev_register succeed but the kernel didn't even detect the
        # expected IP blocks — that means the harness drifted. Treat as soft fail.
        reason="missing expected IP blocks: ${missing_ip[*]}"
    else
        pass=1
    fi
else
    reason="no '[drm] Initialized amdgpu' marker in log"
fi

{
    echo "qemu_log=$QEMU_LOG"
    echo "init_line=${init_line:-}"
    echo "fb0_line=${fb0_line:-}"
    echo "fb0_node=${fb0_node:-}"
    echo "missing_ip_blocks=${missing_ip[*]:-}"
    echo "fail_oops=${fail_oops:-}"
    echo "fail_atombios=${fail_atombios:-}"
    echo "fail_firmware=${fail_firmware:-}"
    echo "fail_ring=${fail_ring:-}"
    echo "pass=$pass"
    echo "reason=$reason"
} >"$PROOF"

if [[ "$QUIET" != "1" ]]; then
    if [[ "$pass" = "1" ]]; then
        echo "[check-amdgpu] PASS  $init_line"
        if [[ -n "$fb0_line" ]]; then
            echo "[check-amdgpu]       $fb0_line"
        fi
    else
        echo "[check-amdgpu] FAIL  $reason"
    fi
    echo "[check-amdgpu] proof=$PROOF"
fi

[[ "$pass" = "1" ]]
