# BusyBox sh: report enumeration and binding; the aperture stage alone installs the probe.
D=/sys/bus/pci/devices/$DEV_PCI
[ -r "$D/vendor" ] && [ -r "$D/device" ] || { echo 'NAVI22 PCI missing'; exit 1; }
identity="$(cat "$D/vendor"):$(cat "$D/device")"
echo "NAVI22 PCI $identity"
[ "$identity" = 0x1002:0x73df ] || exit 1
if [ -L "$D/driver" ]; then
    echo "NAVI22 driver $(readlink -f "$D/driver")"
    exit 0
else
    echo 'NAVI22 driver not bound'
fi
if [ -x /bin/navi22-vram ]; then
    /bin/navi22-vram "$DEV_PCI" || exit 1
    set -o pipefail
    digest=$(/bin/navi22-vram "$DEV_PCI" --rom | sha256sum) || exit 1
    echo "NAVI22 SMUIO ROM SHA256 ${digest%% *}"
fi
