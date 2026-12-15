#!/usr/bin/env bash
# commit_series.sh REPO GITIGNORE
# Turns the current working tree of REPO into a series of area commits.
# Pathspec-based (not file lists), so it can be re-run on a later tree state.
# Only touches the index and .git (plus writing REPO/.gitignore); never
# rewrites other working-tree files.  Stops on the first error.
set -euo pipefail
R="$1"; GI="$2"
cd "$R"
T='Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>'
commit() { # commit "subject" "body" -- pathspec...
    local subj="$1" body="$2"; shift 3
    git add -A -- "$@"
    if git diff --cached --quiet; then echo "skip (nothing staged): $subj"; return; fi
    git commit -q -m "$subj" -m "$body" -m "$T"
    echo "$(git log --oneline -1)  ($(git show --stat --format= HEAD | tail -1))"
}

# 1. ignore rules + untrack build output
cp "$GI" .gitignore
git rm -r -q --cached --ignore-unmatch bin obj
commit "Add a real .gitignore; stop tracking bin/ and obj/ build output" \
"bin/ and obj/ were committed before the old ignore rule existed. Ignore
.NET output at any depth, caches (.cache/ is the b/w build store and wave
state), run directories, logs, disk images, the generated QEMU/libvfio-user/
IGT trees under fakegpu/, NativeAOT out/ dirs and Python caches." -- .gitignore

# 2. compiler
commit "Compiler: crypto assembler, no-alloc checker, codegen and GC fixes" \
"Work accumulated since the x86 GC commits: CryptoAsm mini assembler with
SHA/AES/ChaCha routines (replacing the StructuredAsm-based Crypto.fs),
NoAllocCheck pass, codegen fixes (join registers, x <- if, codegen stack,
printf args, try handlers, name hygiene, stale GC slots, ...), new
clflush/sfence/wbinvd intrinsics, and regression tests (test_*.fsx)." \
-- ':(glob)*.fs' fsc.fsproj ':(glob)test_*.fsx' fuzz_join.py

# 3. OS
commit "OS: drivers, ACPI, storage, display, ring-3 procs and build lists" \
"New drivers and services (ACPI interpreter + service, AHCI/NVMe/storage
stack, Intel display/modeset/DP/HDMI/TypeC, igc NIC, I2C-HID/LPSS/PCH GPIO,
EC, input, GPU BOs and GT compute client, mbench), isolated (ring-3) procs
with user blobs, os/files.txt build list, plus the OS helper scripts." \
-- os user scripts/check_os_files.sh scripts/os_files.sh scripts/os_kvm.sh \
   scripts/make_usb_image.sh scripts/smp_yield_stress.sh scripts/test_os_sleep.sh \
   scripts/test_compositor.sh scripts/storage

# 4. fake Intel GPU (+ the Python reference backend and its probe scripts)
commit "fakegpu: emulated Intel Gen12 GPU (F# model, NativeAOT, QEMU device, harness)" \
"Core F# model (display, GT, GuC, execlists, compute, ...), NativeAOT C-ABI
library, vfio-user frontend, the in-QEMU fsc-pci-model device (patch +
editable source, pinned QEMU 11.1.4 via build.sh), Linux-verdict harness
with reference captures, IGT build script and multi-device hooks; plus the
Python vfio-user backend and Linux probe scripts it grew out of." \
-- fakegpu scripts/fake_gpu_vfio_user.py scripts/fake_gpu_ivshmem_host.py \
   scripts/make_amd_atom_rom.py scripts/probe_linux_gpu_vfio_user.sh \
   scripts/run_fake_gpu_vfio_user.sh scripts/run_fake_gpu_ivshmem.sh \
   scripts/drm_kms_probe.c docs/fake_gpu_qemu.md docs/intel_roadmap.md

# 5. other device models, one commit each
commit "fakenic: emulated Intel I226 (igc) and Realtek RTL8125 NIC models" "" -- fakenic
commit "fakehid: emulated I2C-HID touchpad, LPSS/GPIO and embedded controller" "" -- fakehid
commit "fakeusb: emulated USB devices (UVC webcam profiles)" "" -- fakeusb
commit "fakewifi: emulated Intel iwlwifi and MediaTek MT7922 Wi-Fi + air medium" "" -- fakewifi

# 6. shared harness
commit "harness: multi-device VM, ACPI difftest, crypto vectors, no-alloc and fsc repro tests" "" -- harness

# 7. build + integration tools
commit "tools: b build/VM-slot service and w wave integration tool" "" -- tools

# 8. docs and anything left
commit "Docs: review notes" "" -- REVIEW_NOTES.md docs
git status --porcelain | sed 's/^/LEFT OVER: /'
