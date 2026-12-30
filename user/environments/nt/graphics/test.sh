#!/usr/bin/env bash
# Usage: RBT_NT_CACHE=/abs/cache RBT_GPU_SRC=/abs/rbt-gpu/src bash test.sh ABSOLUTE_OUT
# Runs the four Direct3D methods of Microsoft's unmodified Tutorial 2 against the published NT
# image in OUT, on a physical GPU. OUT must be fresh: this adds OUT/vertices and OUT/tutorial.dll,
# and writes nowhere else unless DIRECTX_SAMPLES_CACHE names a cache to fill.
# A second process then checks that the GPU service itself refuses to present.
# RBT_NT_COMBINED=1 (default 0) also runs ../combined.py last. It needs avi_reader.obj from ../test.sh
# and the side facades from ../publish.sh in OUT, as `build.sh nt OUT --test` leaves them.
set -euo pipefail
unset CDPATH

die() { echo "test.sh: $*" >&2; exit 2; }

[[ $# -eq 1 && $1 == /* && -d $1 ]] || die 'usage: test.sh ABSOLUTE_OUT'
[[ ${RBT_NT_CACHE:-} == /* ]] || die 'RBT_NT_CACHE must be an absolute path'
[[ ${RBT_GPU_SRC:-} == /* && -d $RBT_GPU_SRC ]] || die 'RBT_GPU_SRC must be an absolute existing directory'
out=$(cd -- "$1" && pwd -P)
here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
work=$out/vertices
[[ -f $out/rbt_nt.dll && -f $out/d3d9.dll ]] || die "no published NT image with d3d9.dll in $out"
[[ ! -e $work && ! -e $out/tutorial.dll ]] || die "OUT is not fresh: $out"
case ${RBT_NT_COMBINED-0} in
    0) ;;
    1)
        for input in "$here/../combined.py" "$out"/avi_reader.obj "$out"/rbt_{kernel32,ntdll,d3d9}.{lib,dll}; do
            [[ -f $input && -s $input ]] || die "RBT_NT_COMBINED=1 needs a nonempty $input"
        done ;;
    *) die "RBT_NT_COMBINED must be 0 or 1, not '$RBT_NT_COMBINED'" ;;
esac

mkdir -- "$work" "$work/tmp"
# Keep the temporary files and caches of the compiler, dotnet and the GPU driver in OUT too.
export TMPDIR=$work/tmp XDG_CACHE_HOME=$work/xdg-cache DOTNET_CLI_HOME=$work/dotnet
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false
export DIRECTX_SAMPLES_CACHE=${DIRECTX_SAMPLES_CACHE:-$work/cache}
# As in ../test.sh
export RBT_ENGINE_CACHE="$RBT_NT_CACHE/engine-amd64" RBT_NT_DESKTOP_SPLIT=1
unset NT_CAPDLLS

# Only the definitions: the script starts building at its bare vertices_objects line.
source <(sed '/^vertices_objects$/,$d' "$here/../../../win/d3d9/tests/vertices.sh")
vertices_source "$work/Vertices.cpp"

(
    cd -- "$work"
    clang --target=x86_64-w64-windows-gnu -std=c++17 -O2 -nostdinc++ -fno-exceptions -fno-rtti \
        -fno-stack-protector -fno-unwind-tables -fno-asynchronous-unwind-tables \
        -ffunction-sections -fdata-sections \
        -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
        -isystem /usr/x86_64-w64-mingw32/include -c Vertices.cpp -o client.obj
    # Drop only the unused window code, and with it the USER32 and KERNEL32 imports.
    # The dollar signs are part of the section names.
    x86_64-w64-mingw32-objcopy '--remove-section=.text$_Z7MsgProcP6HWND__jyx' \
        '--remove-section=.text$wWinMain' --remove-section=.llvm_addrsig --strip-unneeded \
        client.obj methods.obj
    lld-link /machine:x64 /dll /noentry /timestamp:0 /subsystem:windows /opt:ref /nodefaultlib /base:0x195000000 \
        /out:"$out/tutorial.dll" /implib:tutorial.lib \
        /export:InitD3D=_Z7InitD3DP6HWND__ /export:InitVB=_Z6InitVBv \
        /export:Render=_Z6Renderv /export:Cleanup=_Z7Cleanupv \
        /export:g_pVB,DATA /export:g_pd3dDevice,DATA /export:g_pD3D,DATA \
        methods.obj /usr/x86_64-w64-mingw32/lib/libd3d9.a
)

export PYTHONPATH="$RBT_NT_CACHE/pefile.whl:$here/.."
# The timeout also signals the GPU service, which is in the same process group.
vertices=(timeout --kill-after=5 60 /usr/bin/python3 -B "$here/vertices.py" "$out")
"${vertices[@]}"
# RBT_RENDER_CAPTURE may only record the run above.
env -u RBT_RENDER_CAPTURE "${vertices[@]}" --deny-present
if [[ ${RBT_NT_COMBINED-0} == 1 ]]; then
    env -u RBT_RENDER_CAPTURE timeout --kill-after=5 90 /usr/bin/python3 -B "$here/../combined.py" "$out"
fi
