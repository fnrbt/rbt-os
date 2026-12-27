#!/usr/bin/env bash
# Usage under tools/build/b run: scripts/build_rbt_kernel.sh OUT [full|net|tcp|webnet|firmware|trap|vheap]
# Focused profiles select from the production manifest in order.
set -eu
ROOT=$(cd "$(dirname "$0")/.." && pwd)
W=$(realpath -m "${1:?output directory required}")
mkdir -p "$W"
profile=${2:-full}
fail() { echo "FAIL: $*" >&2; exit 1; }
[ -n "${RBTC:-}" ] || { echo "EFI BUILD FAILED"; fail "RBTC not set (b exports it when tools/build/rbt.pin exists)"; }
[ -f "$RBTC" ] || { echo "EFI BUILD FAILED"; fail "RBTC=$RBTC is missing"; }
case "$RBTC" in *.dll) RUN=(dotnet "$RBTC") ;; *) RUN=("$RBTC") ;; esac

[[ -f ${B_PIN_OSIMG:-} ]] || { echo "EFI BUILD FAILED"; fail "B_PIN_OSIMG missing (run under b)"; }
OSIMG=(dotnet "$B_PIN_OSIMG")
files=("$ROOT/os/rbt_prelude.fs")
case $profile in full|net|tcp|webnet|firmware|trap|vheap) ;; *) fail "unknown kernel profile $profile" ;; esac
manifest=$profile
case $manifest in tcp|webnet|firmware) manifest=net ;; esac
while read -r path rest; do
    [[ -n $path && $path != '#'* ]] || continue
    case $manifest:$path in
        full:*|*:os/rc_attrs.fs|*:os/units.fs|*:os/raw.fs|*:os/addr.fs|*:os/time.fs|*:os/hw.fs|*:os/mem.fs|*:os/stubs.fs|*:os/rt_str.fs|*:os/base.fs|*:os/rt_boot.fs|*:os/page.fs|*:os/dev.fs|*:os/rt.fs|*:os/ipc.fs|*:os/rt_heap.fs|*:os/proc.fs|*:os/addr_k.fs) ;;
        net:os/kernel.fs|net:os/cpuinfo.fs|net:os/crypto.fs|net:os/scsi.fs|net:os/virtio.fs|net:os/pci.fs|net:os/pci_enum.fs|net:os/ioapic.fs|net:os/acpi_client.fs|net:os/netdev.fs|net:os/net.fs|net:os/udp.fs|net:os/ipv6.fs|net:os/tcp.fs|net:os/netsvc.fs|net:os/rtl8125.fs|net:os/e1000.fs|net:os/vnet.fs|net:os/ndtest.fs|net:os/igc.fs|net:models/nic/regs/*.fs) ;;
        vheap:os/cpuinfo.fs|vheap:os/pci.fs|vheap:os/ioapic.fs|vheap:os/pci_enum.fs|vheap:os/user_cpu.fs) ;;
        vheap:os/ap.fs)
            # CPU start-up only: suspend and the panic screen need the drivers.
            grep -q '^// Suspend from a scheduler boundary' "$ROOT/$path" || fail "ap.fs start-up section moved"
            sed '/^\/\/ Suspend from a scheduler boundary/,$d' "$ROOT/$path" > "$W/ap.fs"
            files+=("$W/ap.fs"); continue ;;
        *)
            case $profile:$path in
                firmware:os/fwclient.fs|firmware:os/fwsvc.fs|firmware:os/bdev.fs|firmware:os/block_cache.fs|firmware:os/vtd.fs|firmware:os/amdvi.fs|firmware:os/iommu.fs|firmware:os/nvme.fs|firmware:os/ahci.fs|firmware:os/sdhci.fs|firmware:os/fat32.fs|firmware:os/jfs.fs|firmware:os/vfs.fs|firmware:os/storage.fs|firmware:os/wifi.fs|firmware:os/wlan.fs|firmware:os/wpa.fs|firmware:os/iwl.fs|firmware:os/mt7922.fs|firmware:os/wifitest.fs) ;;
                *) continue ;;
            esac ;;
    esac
    if [[ $path == os/kernel.fs ]]; then
        case $profile in
            net|webnet) files+=("$ROOT/os/ndtest.fs") ;;
            firmware) files+=("$ROOT/os/wifitest.fs") ;;
        esac
    fi
    if [[ $profile == tcp && $path == os/kernel.fs ]]; then files+=("$ROOT/scripts/rbt_tcp6_probe.fs"); fi
    files+=("$ROOT/$path")
done < "$ROOT/os/files.txt"
case $profile in
    net|tcp|firmware) files+=(--define NETWORK_PROBE "$ROOT/scripts/rbt_network_main.fs") ;;
    webnet) files+=(--define NETWORK_PROBE "$ROOT/user/browser/WebNet.fs" "$ROOT/scripts/rbt_web_net_probe.fs") ;;
    trap) files+=("$ROOT/scripts/rbt_layer_test.fs" "$ROOT/scripts/rbt_div_trap_main.fs") ;;
    vheap) files+=("$ROOT/scripts/rbt_vheap_smp_main.fs") ;;
esac
if [[ $profile == tcp ]]; then files+=(--define TCP_PROBE); fi
if [[ $profile == firmware ]]; then files+=(--define FIRMWARE_PROBE); fi
(cd "$W" && "${RUN[@]}" --kernel -o "$W/k.rbo" --entry main --define ADDR64 --define RBT "${files[@]}") > "$W/rbtc.log" 2>&1 \
    || { grep -v jit-codegen "$W/rbtc.log" | head -35; echo "EFI BUILD FAILED"; fail "rbtc --kernel $profile (see $W/rbtc.log)"; }
for f in k.rbo k.kernel.rbo k.runtime.rbo; do
    [[ -s $W/$f ]] || { cat "$W/rbtc.log"; echo "EFI BUILD FAILED"; fail "rbtc wrote no $f"; }
done
EFI=$W/esp/EFI/BOOT/BOOTX64.EFI
mkdir -p "$(dirname "$EFI")"
objects=("$W/k.rbo" "$W/k.kernel.rbo" "$W/k.runtime.rbo")
if [[ $profile != trap && $profile != vheap ]]; then objects+=("$W/k.crypto.rbo"); fi
"${OSIMG[@]}" link -o "$EFI" --map "$W/image.map" "${objects[@]}" > "$W/link.log" 2>&1 \
    || { cat "$W/link.log"; echo "EFI BUILD FAILED"; fail "osimg link"; }
echo "EFI: $EFI sha256=$(sha256sum "$EFI" | cut -c1-16) built=$(stat -c %Y "$EFI")"
