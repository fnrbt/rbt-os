#!/usr/bin/env bash
# Usage under tools/build/b run: scripts/build_rbt_kernel.sh OUT [full|net|tcp|webnet|firmware|trap|vheap]
# Focused profiles select from the production manifest in order.
set -eu
ROOT=$(cd "$(dirname "$0")/.." && pwd)
W=$(realpath -m "${1:?output directory required}")
mkdir -p "$W"
profile=${2:-full}
fail() { echo "FAIL: $*" >&2; exit 1; }
# Full images need the complete link graph, including private driver objects.
if [[ $profile == full ]]; then
    image=${B_PIN_EFI:-}
    if [[ -z $image ]]; then image=$(B_ROOT="${B_ROOT:-$ROOT}" "$ROOT/tools/build/b" path efi); fi
    mkdir -p "$W/esp/EFI/BOOT"
    cp "$image" "$W/esp/EFI/BOOT/BOOTX64.EFI"
    cp "$(dirname "$image")/image.map" "$W/image.map"
    exit 0
fi
[ -n "${RBTC:-}" ] || { echo "EFI BUILD FAILED"; fail "RBTC not set (b exports it when tools/build/rbt.pin exists)"; }
[ -f "$RBTC" ] || { echo "EFI BUILD FAILED"; fail "RBTC=$RBTC is missing"; }
case "$RBTC" in *.dll) RUN=(dotnet "$RBTC") ;; *) RUN=("$RBTC") ;; esac

[[ -f ${B_PIN_OSIMG:-} ]] || { echo "EFI BUILD FAILED"; fail "B_PIN_OSIMG missing (run under b)"; }
OSIMG=(dotnet "$B_PIN_OSIMG")
files=("$ROOT/os/rbt_prelude.fs")
case $profile in net|tcp|webnet|firmware|trap|vheap) ;; *) fail "unknown kernel profile $profile" ;; esac
manifest=$profile
case $manifest in tcp|webnet|firmware) manifest=net ;; esac
while read -r path rest; do
    [[ -n $path && $path != '#'* ]] || continue
    case $manifest:$path in
        net:lib/protocols/Rbt.Contracts.fsproj)
            B_ROOT="$ROOT" "$ROOT/tools/build/b" contract-sources "$W/contracts" > "$W/contracts.txt"
            while read -r src; do
                if [[ $src == /* ]]; then files+=("$src"); else files+=("$ROOT/$src"); fi
            done < "$W/contracts.txt"
            continue ;;
        *:os/rc_attrs.fs|*:os/units.fs|*:os/raw.fs|*:os/addr.fs|*:os/time.fs|*:os/hw.fs|*:os/mem.fs|*:os/arch/x64/stubs.fs|*:os/rt_str.fs|*:os/base.fs|*:os/rt_boot.fs|*:os/page_scalar.fs|*:os/page.fs|*:os/dev.fs|*:os/rt.fs|*:os/ipc_scalar.fs|*:os/ipc.fs|*:os/rt_heap.fs|*:os/proc.fs|*:os/addr_k.fs) ;;
        net:os/kernel.fs|net:os/arch/x64/cpuinfo.fs|net:lib/crypto/crypto.fs|net:drivers/storage/scsi.fs|net:drivers/virtio/SplitRing.fs|net:drivers/virtio/virtio.fs|net:os/pci.fs|net:os/pci_enum.fs|net:os/ioapic.fs|net:lib/protocols/acpi_client.fs|net:services/network/netdev.fs|net:services/network/net.fs|net:services/network/udp.fs|net:services/network/ipv6.fs|net:services/network/tcp.fs|net:services/network/netsvc.fs|net:drivers/network/rtl8125.fs|net:drivers/network/e1000.fs|net:drivers/network/vnet.fs|net:harness/probes/ndtest.fs|net:drivers/network/igc.fs|net:models/nic/regs/*.fs) ;;
        vheap:os/arch/x64/cpuinfo.fs|vheap:os/pci.fs|vheap:os/ioapic.fs|vheap:os/pci_enum.fs|vheap:os/user_cpu.fs) ;;
        vheap:os/ap.fs)
            # CPU start-up only: suspend and the panic screen need the drivers.
            grep -q '^// Suspend from a scheduler boundary' "$ROOT/$path" || fail "ap.fs start-up section moved"
            sed '/^\/\/ Suspend from a scheduler boundary/,$d' "$ROOT/$path" > "$W/ap.fs"
            files+=("$W/ap.fs"); continue ;;
        *)
            case $profile:$path in
                firmware:lib/protocols/WireIpc.fs) ;;
                firmware:lib/protocols/fwclient.fs|firmware:services/storage/fwsvc.fs|firmware:services/storage/bdev.fs|firmware:services/storage/block_cache.fs|firmware:os/vtd.fs|firmware:os/amdvi.fs|firmware:os/iommu.fs|firmware:drivers/storage/nvme.fs|firmware:drivers/storage/ahci.fs|firmware:drivers/storage/sdhci.fs|firmware:services/storage/fat32.fs|firmware:lib/storage/BlockClient.fs|firmware:lib/storage/VfsScope.fs|firmware:lib/storage/Jfs2.fs|firmware:services/storage/MountedDocuments.fs|firmware:services/storage/jfs.fs|firmware:services/storage/vfs.fs|firmware:services/storage/storage.fs|firmware:services/network/wifi.fs|firmware:services/network/wlan.fs|firmware:services/network/wpa.fs|firmware:drivers/network/iwl.fs|firmware:drivers/network/mt7922.fs|firmware:harness/probes/wifitest.fs) ;;
                *) continue ;;
            esac ;;
    esac
    if [[ $path == os/kernel.fs ]]; then
        case $profile in
            net|webnet) files+=("$ROOT/harness/probes/ndtest.fs") ;;
            firmware) files+=("$ROOT/harness/probes/wifitest.fs") ;;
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
if [[ $manifest == net ]]; then
    objects+=("$W/k.crypto.rbo")
    # Use the same private units as the full image. Otherwise these probes
    # link but cannot bind the controller when they boot.
    vnet=$(B_ROOT="$ROOT" "$ROOT/tools/build/b" path driver-vnet)
    objects+=(--actor 11 "$vnet")
    if [[ $profile == firmware ]]; then
        nvme=$(B_ROOT="$ROOT" "$ROOT/tools/build/b" path driver-nvme)
        objects+=(--actor 10 "$nvme")
    fi
fi
"${OSIMG[@]}" link -o "$EFI" --map "$W/image.map" "${objects[@]}" > "$W/link.log" 2>&1 \
    || { cat "$W/link.log"; echo "EFI BUILD FAILED"; fail "osimg link"; }
echo "EFI: $EFI sha256=$(sha256sum "$EFI" | cut -c1-16) built=$(stat -c %Y "$EFI")"
