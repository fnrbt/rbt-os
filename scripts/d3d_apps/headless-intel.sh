#!/usr/bin/env bash
# Run a prebuilt reference.exe (see reference.sh) on stock WineD3D with Intel
# hardware: WineD3D -> OpenGL -> Mesa Zink -> Intel ANV -> i915, under Xvfb.
# Usage: WINE_BIN=/absolute/path/wine WINEPREFIX=/absolute/private/dir \
#            bash headless-intel.sh REFERENCE_EXE OUTDIR
#
# Setup: an unprivileged user with read/write access to renderD128; Wine, Xvfb,
# xvfb-run and mesa-vulkan-drivers already installed; and a fresh WINEPREFIX,
# dedicated to this script and never shared, that this user has already initialized
# with the same Wine (wineboot -i) and that has no Wine processes still running.
# Nothing is installed or changed outside OUTDIR and WINEPREFIX. The caller
# transfers files, drops privileges and serializes runs. This script never stops
# a wineserver; it relies on xvfb-run's ordinary teardown.
#
# Tested setup: stock Ubuntu Wine 10.0~repack-12ubuntu1, extracted locally rather
# than installed. Keep usr/lib/x86_64-linux-gnu/wine ($tool below) and usr/share/wine
# (including nls) from the same Wine tree, with x86_64-windows/zlib1.dll dereferenced.
# Xvfb and xvfb-run must be on PATH; private copies alongside are fine.
# Run as an unprivileged user in the render group, with its own HOME. Unset
# XDG_RUNTIME_DIR and TMPDIR if there is no /run/user/<uid>. With WINE_BIN (absolute)
# and a dedicated WINEPREFIX exported, initialize the prefix once:
#   LIBGL_ALWAYS_SOFTWARE=1 WINEDLLOVERRIDES="mscoree,mshtml=" \
#       xvfb-run -a "$WINE_BIN" wineboot -i
# Ubuntu's split build may then also need:
#   cp -L "$tool/x86_64-windows/zlib1.dll" "$WINEPREFIX/drive_c/windows/system32/"
# Render with the unmodified reference.exe that reference.sh built, then check that
# provenance.txt ends in "status: complete" and decode the frames:
#   bash headless-intel.sh /path/to/pipeline/reference.exe OUTDIR
#   python3 exact.py OUTDIR
# No monitor, desktop session or hardware WSI is needed.
#
# OUTDIR must be absent or empty. banana.bmp beside REFERENCE_EXE is copied too.
# A good run has "status: complete" as the last line of OUTDIR/provenance.txt.
set -euo pipefail
umask 077

die() { echo "headless-intel.sh: $*" >&2; exit 1; }

[[ $# == 2 && -n $1 && -n $2 ]] || {
    echo "usage: WINE_BIN=/abs/wine WINEPREFIX=/abs/dir bash ${0##*/} REFERENCE_EXE OUTDIR" >&2
    exit 2
}
((EUID != 0 && UID != 0)) || die "refusing to run as root"

wine=${WINE_BIN:-}
prefix=${WINEPREFIX:-}
[[ $wine == /* && -f $wine && -x $wine ]] || die "WINE_BIN must be an absolute path to Wine"
[[ $prefix == /* && -d $prefix ]] || die "WINEPREFIX must be an absolute directory"
[[ -O $prefix && -f $prefix/system.reg &&
    -f $prefix/drive_c/windows/system32/kernel32.dll ]] ||
    die "WINEPREFIX is not an initialized prefix owned by this user: $prefix"
[[ -f $1 && -r $1 ]] || die "cannot read $1"
exe=$(realpath -- "$1")
for tool in Xvfb xvfb-run timeout dpkg-query sha256sum; do
    type -P "$tool" >/dev/null || die "$tool is not in PATH"
done

# The GPU must be the expected one, and usable by this user.
node=/dev/dri/renderD128
sys=/sys/class/drm/renderD128/device
icd=/usr/share/vulkan/icd.d/intel_icd.json
[[ -e $sys/driver ]] || die "no driver bound at $sys"
driver=$(basename -- "$(realpath -- "$sys/driver")")
vendor=$(<"$sys/vendor")
device=$(<"$sys/device")
[[ $driver == i915 && $vendor == 0x8086 && $device == 0x7d67 ]] ||
    die "renderD128 is $driver $vendor:$device, expected i915 0x8086:0x7d67"
[[ -c $node && -r $node && -w $node ]] || die "no read/write access to $node"
[[ -r $icd ]] || die "missing $icd"

# GL_RENDERER does not identify a render node, so nothing below could prove which
# of two Intel GPUs rendered. Refuse rather than guess.
other=/sys/class/drm/renderD129/device/vendor
if [[ -e /dev/dri/renderD129 && -e $other ]]; then
    other_vendor=$(<"$other")
    [[ $other_vendor != 0x8086 ]] ||
        die "ambiguous GPU: renderD129 is also Intel, and the device used cannot be proven"
fi

if [[ -e $2 || -L $2 ]]; then
    [[ -d $2 ]] || die "not a directory: $2"
    out=$(realpath -- "$2")
    contents=$(find "$out" -mindepth 1 -maxdepth 1 -print -quit)
    [[ -z $contents ]] || die "refusing to overwrite: $2 is not empty"
else
    mkdir -p -- "$2"
    out=$(realpath -- "$2")
fi
cp -- "$exe" "$out/reference.exe"
banana=$(dirname -- "$exe")/banana.bmp
[[ ! -f $banana ]] || cp -- "$banana" "$out/banana.bmp"
cd -- "$out"

# Drop anything inherited that could change the display, renderer or DLLs.
for name in $(compgen -e); do
    case $name in
    DISPLAY | XAUTHORITY | WAYLAND_DISPLAY | WAYLAND_SOCKET | LD_PRELOAD | \
    WINEDLLPATH | WINEARCH | WINE_D3D_CONFIG | DRI_PRIME | NODEVICE_SELECT | \
    LIBGL_* | MESA_* | GALLIUM_* | ZINK_* | VK_* | ANV_* | INTEL_* | \
    __GL_* | __GLX_* | __EGL_* | __NV_* | __VK_*)
        unset "$name" ;;
    esac
done
config=(
    VK_DRIVER_FILES=$icd
    VK_ICD_FILENAMES=$icd
    MESA_LOADER_DRIVER_OVERRIDE=zink
    GALLIUM_DRIVER=zink
    LIBGL_KOPPER_DRI2=true
    'MESA_VK_DEVICE_SELECT=8086:7d67!'
    # Xvfb has no DRI3, so let X11 presentation copy through software. Only the WSI
    # transport is software: the renderer must remain Zink on Intel ANV, with the
    # Intel-only ICD above and no softpipe (GL_RENDERER is checked below). Captures
    # are unaffected, being read by GetRenderTargetData before Present.
    MESA_VK_WSI_DEBUG=sw
    MESA_SHADER_CACHE_DISABLE=true # no cache writes to HOME
    'WINEDLLOVERRIDES=mscoree,mshtml=;d3d9,d3dx9_43,wined3d=b'
    WINEDEBUG=-all,+loaddll,+d3d
)
export "${config[@]}"

wine_real=$(realpath -- "$wine")
wine_version=$("$wine" --version 2>/dev/null) || die "$wine --version failed"
mesa=$(dpkg-query -W -f '${Package} ${Version} ${Architecture}\n' mesa-vulkan-drivers) ||
    die "mesa-vulkan-drivers is not installed"

log=reference.log
screen='-screen 0 1280x1024x24 +extension GLX -nolisten tcp'
started=$(date -u +%Y-%m-%dT%H:%M:%SZ)
status=0
xvfb-run -a -s "$screen" timeout --kill-after=3 25 "$wine" ./reference.exe \
    >"$log" 2>&1 </dev/null || status=$?
((status == 0)) || die "render failed with status $status (124/137: timeout); see $out/$log"

# A zero exit status does not prove that presentation worked.
if bad=$(grep -aiEm1 'zink.*could not create swapchain|X Error of failed request' "$log"); then
    die "presentation failed: $bad; see $out/$log"
fi

# Every frame listed must be X8R8G8B8 (22) or A8R8G8B8 (21), with an exact size.
[[ -s index.tsv ]] || die "no frames in index.tsv; see $out/$log"
frames=0
captures=()
while IFS=$'\t' read -r frame width height format extra || [[ -n $frame ]]; do
    [[ $frame == "$frames" && -z $extra && $format =~ ^2[12]$ &&
        $width =~ ^[1-9][0-9]{0,4}$ && $height =~ ^[1-9][0-9]{0,4}$ ]] ||
        die "bad index.tsv line $((frames + 1))"
    [[ -f $frame.bgra ]] || die "missing $frame.bgra"
    size=$(stat -c %s -- "$frame.bgra")
    ((size == width * height * 4)) ||
        die "$frame.bgra has $size bytes, expected $((width * height * 4))"
    captures+=("$frame.bgra")
    frames=$((frames + 1))
done <index.tsv

# Wine's own DLLs must have rendered it. Only the banana.bmp consumer needs d3dx9_43.
loaded=
dlls=()
for dll in d3d9 wined3d d3dx9_43; do
    loads=$(grep -aiE "Loaded L\".*[\\]$dll\.dll\" at " "$log") || {
        [[ $dll == d3dx9_43 && ! -f banana.bmp ]] || die "no $dll.dll load in $out/$log"
        continue
    }
    dlls+=("$dll")
    if grep -qvE ': builtin[[:space:]]*$' <<<"$loads"; then
        die "$dll.dll was not Wine's builtin; see $out/$log"
    fi
    loaded+=$loads$'\n'
done

# Every GL_RENDERER reported must be Zink on Intel.
gl=$(grep -aE '^([0-9a-f]+:)*trace:d3d:[[:alnum:]_]+ GL_(VENDOR|RENDERER|VERSION): ' "$log" |
    sort -u) || true
renderers=$(grep -F 'GL_RENDERER: ' <<<"$gl") || die "no GL_RENDERER in $out/$log"
while IFS= read -r line; do
    name=${line#*GL_RENDERER: }
    name=${name,,}
    [[ $name == *zink* && $name == *intel* ]] || die "not Zink on Intel: $line"
    [[ ! $name =~ llvmpipe|lavapipe|softpipe|swrast|nvidia ]] || die "wrong renderer: $line"
done <<<"$renderers"

# Hash the prefix's copies, as reference.sh does. Each must be a real builtin, which
# Wine marks at offset 64; a fake DLL says "Wine placeholder DLL" there instead.
stock=()
for dll in "${dlls[@]}"; do
    file=$prefix/drive_c/windows/system32/$dll.dll
    [[ -f $file && -r $file ]] || die "missing $file"
    mark=$(head -c 80 -- "$file" | tail -c +65 | tr -d '\0')
    [[ $mark == 'Wine builtin DLL' ]] || die "not a Wine builtin: $file"
    stock+=("$file")
done

{
    echo "mode: stock WineD3D Zink i915, not Windows"
    echo "started: $started"
    echo "wine: $wine ($wine_version)"
    echo "mesa: $mesa"
    echo "kernel: $(uname -r)"
    for file in /sys/module/i915/version /sys/module/i915/srcversion; do
        [[ ! -r $file ]] || echo "i915 ${file##*/}: $(<"$file")"
    done
    echo "gpu: $driver $vendor:$device at $(basename -- "$(realpath -- "$sys")")"
    for file in revision subsystem_vendor subsystem_device; do
        [[ ! -r $sys/$file ]] || echo "gpu $file: $(<"$sys/$file")"
    done
    printf 'config: %s\n' "${config[@]}" "WINEPREFIX=$prefix"
    [[ -z ${LD_LIBRARY_PATH:-} ]] || echo "config: LD_LIBRARY_PATH=$LD_LIBRARY_PATH"
    echo "xvfb: $screen"
    sed 's/^/loaded: /' <<<"${loaded%$'\n'}"
    sed 's/^/renderer: /' <<<"$gl"
    echo "frames: $frames"
    echo "sha256:"
    inputs=(reference.exe)
    [[ ! -f banana.bmp ]] || inputs+=(banana.bmp)
    sha256sum -- "${inputs[@]}" "$wine_real" "${stock[@]}" index.tsv "${captures[@]}"
    echo "status: complete"
} >provenance.txt

echo "headless-intel.sh: $out ($frames frames, $wine_version)"
