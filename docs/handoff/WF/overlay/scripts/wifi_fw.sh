#!/usr/bin/env bash
# Wi-Fi firmware for the OS and for the Wi-Fi models (track WF).
#
# The blobs are never committed.  This script fetches them from linux-firmware
# at a pinned commit, checks each sha256, and keeps them in a cache outside the
# tree.  The same bytes go to the model (--fw) and onto the ESP.
#
#   scripts/wifi_fw.sh fetch            fetch into the cache, print its dir
#   scripts/wifi_fw.sh path FILE        cache path of one file (e.g. for --fw)
#   scripts/wifi_fw.sh stage ESPDIR     copy into ESPDIR/firmware/<linux path>
#                                       and ESPDIR/FW/<8.3 name>
set -euo pipefail
PIN=217ca6e4deac7617b421ec62bbb43c5c8a520a59      # linux-firmware, 2026-03-18
URL=https://gitlab.com/kernel-firmware/linux-firmware/-/raw/$PIN
CACHE=${WIFI_FW_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/fsc/firmware/$PIN}

# sha256  bytes  linux path  8.3 name
FILES="
a68167801e24ac5c03f594f23ca7c0c1b151c7cfbe97da45ee22206dc2d970bf 1736688 intel/iwlwifi/iwlwifi-so-a0-gf-a0-89.ucode IWLSOA89.UCO
e855e1e545e76a62b2314dfbcdaf36fe12ca5e798b7d00c5e9a1d4740732ff09 55176 intel/iwlwifi/iwlwifi-so-a0-gf-a0.pnvm IWLSOA0.PNV
6d04988f5f44fc41e9404a492291a7a519b38e6aea6369b2f939cd0c70765f5a 137632 mediatek/WIFI_MT7922_patch_mcu_1_1_hdr.bin MT7922PA.BIN
1226f5b30531b2f027897a4a499fb77c31f4a39025c98e5a9896769aaa781fda 1003092 mediatek/WIFI_RAM_CODE_MT7922_1.bin MT7922RA.BIN
"

fetch() {
    mkdir -p "$CACHE"
    echo "$FILES" | while read -r sum size path short; do
        [ -n "$sum" ] || continue
        f=$CACHE/$path
        if [ -f "$f" ] && echo "$sum  $f" | sha256sum -c --status; then continue; fi
        mkdir -p "$(dirname "$f")"
        curl -fsSL --retry 3 -o "$f.part" "$URL/$path"
        if ! echo "$sum  $f.part" | sha256sum -c --status; then
            echo "wifi_fw: sha256 mismatch for $path" >&2
            rm -f "$f.part"; exit 1
        fi
        mv "$f.part" "$f"
    done
}

case "${1:-fetch}" in
fetch) fetch; echo "$CACHE" ;;
path)  fetch >/dev/null; echo "$CACHE/$2" ;;
stage)
    fetch
    D=$2; mkdir -p "$D/FW"
    echo "$FILES" | while read -r sum size path short; do
        [ -n "$sum" ] || continue
        mkdir -p "$D/firmware/$(dirname "$path")"
        cp "$CACHE/$path" "$D/firmware/$path"
        cp "$CACHE/$path" "$D/FW/$short"
    done ;;
*) echo "usage: $0 fetch | path FILE | stage ESPDIR" >&2; exit 2 ;;
esac
