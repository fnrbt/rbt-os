#!/usr/bin/env bash
# Build Microsoft's unmodified Direct3D 9 Tutorial 05 (Textures) as textures.exe
# and render the same object through the native D3D9 DLL, once per requested time.
# Usage: [BUILD_ONLY=1] [GUEST_TRACE=1 | GUEST_KEY_ADVANCE=1 [GUEST_FIXED_CLIENT=1]]
#        [WIDTH=320] [HEIGHT=200] [TIMES=1000] bash textures.sh OUTDIR
#
# WIDTH, HEIGHT and TIMES (comma-separated ms) affect only the native render. For the
# guest's client size and both GUEST_KEY_ADVANCE poses: WIDTH=292 HEIGHT=272 TIMES=0,1000
#
# GUEST_TRACE=1 makes textures.exe a diagnostic build that logs its startup, window
# and texture calls with DbgPrint ("RBT-TUT" lines), and routes D3D9 through trace.c.
#
# GUEST_KEY_ADVANCE=1 makes textures.exe a diagnostic build with a fixed clock, for
# exact comparison with a reference. It presents the 0 ms pose once and waits for Space
# in its window, then presents the 1000 ms pose (the native default) once and waits
# again. A second Space closes the window and exits 0. Holding Space does not repeat.
# Either wait exits 124 after 120 seconds. It cannot be combined with GUEST_TRACE=1.
#
# GUEST_FIXED_CLIENT=1 (requires GUEST_KEY_ADVANCE=1) matches the native defaults instead:
# it resizes the window to a 320x200 client area before Direct3D starts, presents only the
# 1000 ms pose, once, and waits. The first Space closes the window and exits 0. The wait
# still exits 124 after 120 seconds; failure to get a 320x200 client area exits 125.
#
# The native render saves its stderr as OUTDIR/capture.stderr, and each SetTransform
# call's exact bytes as OUTDIR/inputs.txt, three lines per time. To compare inputs with
# stock WineD3D, run "reference.sh textures REFERENCE_OUTDIR" with the same WIDTH,
# HEIGHT and TIMES (the defaults match), then:
#   cmp REFERENCE_OUTDIR/inputs.txt OUTDIR/inputs.txt
#
# The guest needs D3DX9_43.dll (user/win/d3dx9), which is not built here, and
# banana.bmp in its working directory (copied to OUTDIR for staging).
# The native render also needs rbtc; set RBTC to override its default path.
# The sample is MIT licensed; its license is fetched to OUTDIR/textures-src/LICENSE.
set -euo pipefail
[[ $# == 1 ]] || { echo "usage: $0 OUTDIR" >&2; exit 2; }
if [[ ${GUEST_TRACE:-} == 1 && ${GUEST_KEY_ADVANCE:-} == 1 ]]; then
    echo "textures.sh: GUEST_TRACE=1 and GUEST_KEY_ADVANCE=1 are mutually exclusive" >&2
    exit 2
fi
if [[ ${GUEST_FIXED_CLIENT:-} == 1 && ${GUEST_KEY_ADVANCE:-} != 1 ]]; then
    echo "textures.sh: GUEST_FIXED_CLIENT=1 requires GUEST_KEY_ADVANCE=1" >&2
    exit 2
fi
width=${WIDTH:-320} height=${HEIGHT:-200} times=${TIMES:-1000}
if [[ ! $width =~ ^[1-9][0-9]*$ || ! $height =~ ^[1-9][0-9]*$ ]]; then
    echo "textures.sh: WIDTH and HEIGHT must be positive integers" >&2
    exit 2
fi
# No leading zeros: the list is pasted into C++, where they would mean octal.
if [[ ! $times =~ ^(0|[1-9][0-9]*)(,(0|[1-9][0-9]*))*$ ]]; then
    echo "textures.sh: TIMES must be comma-separated milliseconds" >&2
    exit 2
fi
IFS=, read -ra time_list <<<"$times"
for time in "${time_list[@]}"; do
    # The length check keeps the comparison within Bash's 64-bit arithmetic.
    if ((${#time} > 10 || time > 4294967295)); then
        echo "textures.sh: TIMES value $time exceeds 4294967295" >&2
        exit 2
    fi
done
source "$(dirname "${BASH_SOURCE[0]}")/common.sh"

base=https://raw.githubusercontent.com/microsoft/DirectX-SDK-Samples/07e3eaa10e7dd026ec9d95fe326db2d5c4227e1b
tutorial=$base/C%2B%2B/Direct3D/Tutorials/Tut05_Textures
src=$out/textures-src
obj=$out/textures-obj
mkdir -p "$src" "$obj/include"

fetch "$base/LICENSE" \
    c2cfccb812fe482101a8f04597dfc5a9991a6b2748266c47ac91b6a5aae15383 "$src/LICENSE"
fetch "$tutorial/Textures.cpp" \
    d7f599d7da60d5bada9d442fcfafba84d1af9435524afc254658294f24d7b2c4 "$src/Textures.cpp"
fetch "$tutorial/banana.bmp" \
    3c0d97dbf3e31197f189be05a49ea800cb93c5c9827da10800a5f7c0324c11ae "$src/banana.bmp"

# The sample spells it <Windows.h>; the SDK file is lower case.
ln -sfn "$sdk/any-windows-any/windows.h" "$obj/include/Windows.h"

# Zig's MinGW d3dx9.h lacks D3DXMATRIXA16.
cat >"$obj/include/textures-compat.h" <<'EOF'
#include <d3dx9.h>
typedef D3DXMATRIX D3DXMATRIXA16 __attribute__((aligned(16)));
EOF

cxx=("${wincc[@]}" -nostdinc++ -fno-exceptions -fno-rtti
    -Wno-nonportable-include-path -I "$obj/include")

"${cxx[@]}" -include "$obj/include/textures-compat.h" \
    -c "$src/Textures.cpp" -o "$obj/sample.o"

# The guest imports D3DX from the DLL; the host links user/win/d3dx9 statically.
llvm-dlltool -m i386:x86-64 -D d3dx9_43.dll -d "$mingw/lib64/d3dx9_43.def" -l "$obj/d3dx9.lib"
if [[ ${GUEST_TRACE:-} == 1 ]]; then
    if ! grep -q GUEST_TRACE "$here/trace.c"; then
        echo "textures.sh: warning: trace.c has no GUEST_TRACE support; it reports" \
            "failed D3D9 calls with raw Linux syscalls, which are invalid in the guest" >&2
    fi
    # Redirect a copy, so the host capture still gets the original sample.o.
    llvm-objcopy \
        --redefine-sym Direct3DCreate9=TraceDirect3DCreate9 \
        --redefine-sym D3DXCreateTextureFromFileW=TraceTextureW \
        --redefine-sym __imp_RegisterClassExW=__imp_TraceRegisterClassExW \
        --redefine-sym __imp_CreateWindowExW=__imp_TraceCreateWindowExW \
        --redefine-sym __imp_ShowWindow=__imp_TraceShowWindow \
        "$obj/sample.o" "$obj/sample-trace.o"
    "${cxx[@]}" -DGUEST -DGUEST_TRACE -c "$here/textures.cpp" -o "$obj/guest-trace.o"
    "${wincc[@]}" -DGUEST_TRACE -c "$here/trace.c" -o "$obj/d3d9-trace.o"
    printf 'EXPORTS\nDbgPrint\n' >"$obj/ntdll.def"
    llvm-dlltool -m i386:x86-64 -D ntdll.dll -d "$obj/ntdll.def" -l "$obj/ntdll.lib"
    guest textures TexturesEntry "$obj/sample-trace.o" "$obj/guest-trace.o" \
        "$obj/d3d9-trace.o" "$obj/d3dx9.lib" "$obj/ntdll.lib"
elif [[ ${GUEST_KEY_ADVANCE:-} == 1 ]]; then
    pose_symbols=(
        --redefine-sym __imp_timeGetTime=__imp_PoseTimeGetTime
        --redefine-sym __imp_PeekMessageW=__imp_PosePeekMessageW)
    pose_defines=(-DGUEST -DGUEST_KEY_ADVANCE)
    if [[ ${GUEST_FIXED_CLIENT:-} == 1 ]]; then
        pose_symbols+=(--redefine-sym __imp_CreateWindowExW=__imp_PoseCreateWindowExW)
        pose_defines+=(-DGUEST_FIXED_CLIENT)
    fi
    # Redirect a copy, so the host capture still gets the original sample.o.
    llvm-objcopy "${pose_symbols[@]}" "$obj/sample.o" "$obj/sample-pose.o"
    "${cxx[@]}" "${pose_defines[@]}" -c "$here/textures.cpp" -o "$obj/guest-pose.o"
    guest textures TexturesEntry "$obj/sample-pose.o" "$obj/guest-pose.o" "$obj/d3dx9.lib"
else
    "${cxx[@]}" -DGUEST -c "$here/textures.cpp" -o "$obj/guest.o"
    guest textures TexturesEntry "$obj/sample.o" "$obj/guest.o" "$obj/d3dx9.lib"
fi
cp -- "$src/banana.bmp" "$out/banana.bmp"

"${cxx[@]}" "-DBANANA_BMP=\"$src/banana.bmp\"" "-DHOST_TIMES=$times" \
    -c "$here/textures.cpp" -o "$obj/host.o"
if [[ ${BUILD_ONLY:-} != 1 ]]; then
    # The host links RBT's own D3DX. host.o supplies D3DXCreateTextureFromFileW
    # from the embedded bitmap, so the disk version is renamed and discarded.
    win=$here/../../user/win
    rbtc=${RBTC:-$win/../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}
    "$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$obj/d3dx9-fs.obj" \
        "$win/../../../rbt-gpu/src/Core/BlockCompression.fs" \
        "$win/d3d9/Textures.fs" "$win/d3dx9/D3dx9.fs"
    "${wincc[@]}" -std=c23 -ffreestanding -D_KERNEL32_ \
        -DD3DXCreateTextureFromFileW=DiskTextureW \
        -c "$win/d3dx9/d3dx9.c" -o "$obj/d3dx9.obj"

    # native-host.obj defines VirtualAlloc and VirtualFree itself. The full
    # kernel32 import library would resolve them first and make those
    # definitions duplicates, so the host links one without them.
    sed -E "/^Virtual(Alloc|Free)$/d" "$out/lib/kernel32.def" >"$obj/native-kernel32.def"
    llvm-dlltool -m i386:x86-64 -D kernel32.dll -d "$obj/native-kernel32.def" \
        -l "$obj/native-kernel32.lib"

    # LLD resolves the sample's dead wWinMain UI symbols before garbage
    # collection; the image validator enforces their absence from the host PE.
    trace=$out/capture.stderr
    rm -f -- "$trace" "$out/inputs.txt"
    # Not "( ... ) || status=$?", which would disable set -e inside the subshell.
    set +e
    (
        set -e
        export D3D9_NATIVE_WIDTH="$width" D3D9_NATIVE_HEIGHT="$height"
        capture "$obj/sample.o" "$obj/host.o" "$obj/d3dx9.obj" "$obj/d3dx9-fs.obj" \
            "$out/lib/user32.lib" "$obj/native-kernel32.lib"
    ) 2>"$trace"
    status=$?
    set -e
    if ((status)); then
        cat -- "$trace" >&2 || true
        echo "textures.sh: capture failed with status $status; see $trace" >&2
        exit "$status"
    fi
    # Unlike grep -v, sed succeeds when there are no other messages.
    sed '/^TRANSFORM /d' "$trace" >&2
    grep -a '^TRANSFORM ' "$trace" >"$out/inputs.txt" || true
    total=$(grep -ac '' "$out/inputs.txt") || true
    valid=$(grep -acE '^TRANSFORM [0-9A-F]{8} [0-9A-F]{128}$' "$out/inputs.txt") || true
    # World, view and projection, once per time.
    wanted=$((3 * ${#time_list[@]}))
    if ((total != wanted || valid != wanted)); then
        echo "textures.sh: $trace has $total TRANSFORM lines ($valid well-formed)," \
            "expected $wanted" >&2
        exit 1
    fi

    python3 "$here/textures_oracle.py" "$out/banana.bmp" "$width" "$height" "$times" \
        >"$out/textures.json"
    echo "Next, run:"
    printf '%q ' bash "$here/../d3d_diff/run.sh" "$out/capture/frames" "$out/textures.json"
    printf '%q\n' "$out/replay"
fi
