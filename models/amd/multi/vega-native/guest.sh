# BusyBox sh: locate this PCI function's render node, not the first GPU.
pci=/sys/bus/pci/devices/$DEV_PCI
if [ "$(readlink -f "$pci/driver")" != /sys/bus/pci/drivers/amdgpu ]; then
    echo 'VEGA-LINUX FAIL amdgpu not bound'
    exit 1
fi
for sys in "$pci"/drm/renderD*; do
    node=/dev/dri/${sys##*/}
    [ -c "$node" ] || continue
    /bin/vega-cross-engine "$node" || exit 1
    # Reuse the regular Linux bind, debugfs IB and fence checks.
    exec sh /bin/vega-bind-check check
done
echo 'VEGA-LINUX FAIL no render node for this PCI function'
exit 1
