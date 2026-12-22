#!/usr/bin/env bash
# Regenerate patches/0001-hw-display-add-fsc-intel-gpu.patch from
# device/ and the Kconfig/meson wiring, against the QEMU tarball in dl/
# plus the independent upstream fixes. Edit device/, run this, then build.sh.
set -euo pipefail
Q="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$Q/qemu-version.sh"
export TMPDIR="${TMPDIR:-/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackQ}"
mkdir -p "$TMPDIR"
W="$(mktemp -d "$TMPDIR/mkpatch.XXXXXX")"
trap 'rm -rf "$W"' EXIT
# files new in device/tree (not in the tarball) are skipped here and diffed
# against /dev/null below
tar -xJf "$Q/dl/$QEMU_TARBALL" -C "$W" --ignore-failed-read "qemu-$QEMU_VERSION/hw/display/Kconfig" "qemu-$QEMU_VERSION/hw/display/meson.build" \
    "qemu-$QEMU_VERSION/hw/i386/e820_memory_layout.c" "qemu-$QEMU_VERSION/hw/i386/e820_memory_layout.h" \
    $({ (cd "$Q/device/tree" && find . -type f -printf '%P\n')
        sed -n 's|^--- a/||p' "$Q"/patches/0000-*.patch
    } | sort -u | sed "s|^|qemu-$QEMU_VERSION/|") 2>/dev/null || true
for p in "$Q"/patches/0000-*.patch; do
    patch -d "$W/qemu-$QEMU_VERSION" -p1 --quiet --fuzz=0 <"$p"
done
A="$W/qemu-$QEMU_VERSION/hw/display"
B="$W/b"; mkdir -p "$B"
cp "$A/Kconfig" "$A/meson.build" "$B/"
cat >>"$B/Kconfig" <<'KC'

config FSC_INTEL_GPU
    bool
    default y if PCI_DEVICES
    depends on PCI && LINUX && I386 && ISA_BUS
KC
python3 -I - "$B/meson.build" <<'PY'
import sys
p = sys.argv[1]; s = open(p).read()
anchor = "system_ss.add(when: 'CONFIG_BOCHS_DISPLAY', if_true: files('bochs-display.c'))\n"
assert anchor in s, "meson anchor not found"
s = s.replace(anchor, anchor + "system_ss.add(when: 'CONFIG_FSC_INTEL_GPU', if_true: files('fsc_intel_gpu.c'))\n")
open(p, 'w').write(s)
PY
out="$Q/patches/0001-hw-display-add-fsc-intel-gpu.patch"
{
cat <<'HDR'
From: fsc fakegpu track Q
Subject: [PATCH 1/1] hw/display: add fsc-pci-model (alias fsc-intel-gpu), a PCI(e) device backed by a dlopen()ed model

The device model (e.g. the fsc fake Intel GPU) is a shared library
implementing fakegpu_model.h (ABI version 1) plus the optional extensions in
fsc_pci_model.h.  QEMU keeps the PCI header, the BARs and the MSI / MSI-X
capabilities (default: MSI at 0x80; layout from fakegpu_pci_caps); the model
gets BAR MMIO, the rest of config space (incl. its own PCIe/PM capabilities
and, on a PCIe bus, extended config), reset/start/stop and a virtual-clock
timer, and can DMA and raise MSI-X/MSI/INTx (pulse or level) interrupts.
fsc-intel-gpu is the same device under its original name; fsc-platform-model
is the same model host on the ISA bus with no PCI function (aux I/O and MMIO
windows, GSI and GPE lines only), for LPC/eSPI-style devices such as an EC.
hw/acpi: GPE inputs held at a level (acpi_gpe_set_input) and the SCI
computed over the whole GPE0 block, not only GPE byte 0.
The graphics stolen-memory range (from the optional fakegpu_stolen_range
export, or the stolen-base/stolen-size properties) is carved out of E820 RAM
and added as E820_RESERVED before etc/e820 is handed to the firmware.
target/i386 (TCG): package C-state MSRs (PKG_CST_CONFIG_CONTROL and the
PKG_Cn_RESIDENCY counters) served by the device when a model exports
fakegpu_pkg_cstate_limit: PC2/PC8/PC10 residency accrues in TSC ticks while
every vCPU is halted, as deep as the shallowest model limit allows.
hw/pci-host/q35: optional alternate host-bridge identity (mch.x-alt-id,
mch.x-alt-model): firmware sees the Q35 MCH; a model switches 00:00.0 to e.g.
an AMD root complex and serves config 0x60-0x6f / 0xb8-0xbf; reset restores
Q35.

fakegpu_model.h and fsc_pci_model.h are not part of this patch: build.sh
copies them into hw/display/ (models/gpu/Native, models/gpu/qemu/abi).
---
HDR
for f in Kconfig meson.build; do
    diff -u --label "a/hw/display/$f" --label "b/hw/display/$f" "$A/$f" "$B/$f" || true
done
# hw/i386 changes (e820 helper used for the stolen-memory reservation)
for f in "$Q"/device/i386/*; do
    b="$(basename "$f")"
    diff -u --label "a/hw/i386/$b" --label "b/hw/i386/$b" "$W/qemu-$QEMU_VERSION/hw/i386/$b" "$f" || true
done
# other QEMU files changed in place (mirrored paths under device/tree/):
# hw/acpi/core.c + include/hw/acpi/acpi.h (GPE input lines, SCI over the
# whole GPE0 block)
(cd "$Q/device/tree" && find . -type f | sort) | while read -r rel; do
    rel="${rel#./}"
    if [[ -e "$W/qemu-$QEMU_VERSION/$rel" ]]; then
        diff -u --label "a/$rel" --label "b/$rel" "$W/qemu-$QEMU_VERSION/$rel" "$Q/device/tree/$rel" || true
    else
        diff -u --label /dev/null --label "b/$rel" /dev/null "$Q/device/tree/$rel" || true
    fi
done
diff -u --label /dev/null --label b/hw/display/fsc_intel_gpu.c /dev/null "$Q/device/fsc_intel_gpu.c" || true
} >"$out"
echo "wrote $out"
