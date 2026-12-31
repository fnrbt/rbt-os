#!/usr/bin/env bash
# Host test: drivers/usb/xhci.fs against a scripted controller. No kernel build,
# no virtual machine and no hardware; takes a few seconds.
set -euo pipefail
cd "$(dirname -- "${BASH_SOURCE[0]}")/.."
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
sdk=$(dotnet --version)
root=$(dotnet --list-sdks | sed -n "s/^${sdk//./\\.} \[\(.*\)\/sdk\]$/\1/p" | head -n 1)
fsharp=$root/sdk/$sdk/FSharp
runtime=$(find "$root/shared/Microsoft.NETCore.App" -mindepth 1 -maxdepth 1 -name "${sdk%%.*}.*" | sort -V | tail -n 1)
refs=()
for lib in "$runtime"/System*.dll "$runtime/netstandard.dll" "$runtime/mscorlib.dll"; do
    [[ $lib == *.Native.dll ]] || refs+=("-r:$lib")
done
# Two edits: raw overlays become classes (see xhci_host.fs), and the console goes.
# The diagnostic console shares the driver's file but needs most of the kernel.
marker='// Console translation: HID usage -> ASCII, unshifted'
grep -Fxq -- "$marker" drivers/usb/xhci.fs
sed -e "\\|^$marker\$|,\$d" -e 's/^\[<Struct; RawOverlay>\]$/[<RawOverlay>]/' drivers/usb/xhci.fs > "$work/xhci.fs"
# FS0064: the driver's untyped helpers. FS3370, FS0025: as in the kernel build.
dotnet "$fsharp/fsc.dll" --nologo --noframework --target:exe --out:"$work/test.dll" --nowarn:9,25,64,3370 \
    -r:"$fsharp/FSharp.Core.dll" "${refs[@]}" \
    os/units.fs scripts/xhci_host.fs scripts/xhci_model.fs lib/protocols/Wire.fs lib/protocols/Input.protocol.fs \
    lib/protocols/UsbHidWire.fs drivers/input/usb_hid.fs \
    drivers/input/touchscreen.fs services/input/input.fs services/input/UsbHidHost.fs \
    drivers/network/usb_cdc_ncm.fs drivers/network/usb_r8152.fs drivers/usb/gamepad.fs \
    "$work/xhci.fs" scripts/test_xhci_composite.fs
cp "$fsharp/FSharp.Core.dll" "$work"
printf '{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"%s"}}}' "${runtime##*/}" > "$work/test.runtimeconfig.json"
timeout 60 dotnet "$work/test.dll"
