# Sourced by build-client.sh from user/win, after d3d9.dll is built and before
# client.exe is linked. Uses work, sdk, rbtc, roscc, rosincludes and link; sets
# client.obj and libraries, and adds kernel32.dll to outputs.
#
# check.sh sources it with --objects, which stops before kernel32.dll and needs
# neither rbtc, link nor outputs. Without arguments $1 is build-client.sh's own,
# always an absolute path.
#
# Builds Microsoft's Direct3D 9 Tutorial 2 from its unmodified, pinned source.
# It sees only SDK headers and SDK import libraries, never our DLLs' own.

vertices_source() (
    pin=07e3eaa10e7dd026ec9d95fe326db2d5c4227e1b
    hash=eafd032bbe86e1269b7756341998438badf56aeeca10fad190cbf48f2ff67731
    path=C%2B%2B/Direct3D/Tutorials/Tut02_Vertices/Vertices.cpp
    cache=${DIRECTX_SAMPLES_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/fsc-directx-sdk-samples/$pin}
    mkdir -p "$cache" "$(dirname "$1")"
    if [[ ! -f $cache/$hash ]]; then
        tmp=$(mktemp "$cache/.source.XXXXXXXX")
        trap 'rm -f "$tmp"' EXIT
        curl -fsSL "https://raw.githubusercontent.com/microsoft/DirectX-SDK-Samples/$pin/$path" -o "$tmp"
        printf '%s  %s\n' "$hash" "$tmp" | sha256sum --check --status ||
            { echo 'Vertices.cpp: downloaded file has the wrong checksum' >&2; exit 1; }
        mv "$tmp" "$cache/$hash"
    fi
    cp "$cache/$hash" "$1"
    printf '%s  %s\n' "$hash" "$1" | sha256sum --check --status ||
        { echo "Vertices.cpp: wrong checksum in $cache" >&2; exit 1; }
)

# vertices_sdk_library DLL: write $work/sdk-DLL.lib from the MinGW SDK's own
# export list. Some lists are templates for the C preprocessor.
vertices_sdk_library() {
    local mingw=${sdk%/include}/mingw def=$work/sdk-$1.def dir
    for dir in lib64 lib-common; do
        if [[ -f $mingw/$dir/$1.def ]]; then
            cp "$mingw/$dir/$1.def" "$def"
            break
        elif [[ -f $mingw/$dir/$1.def.in ]]; then
            clang -E -P -w -undef -x c -DDEF_X64 -I "$mingw/def-include" "$mingw/$dir/$1.def.in" -o "$def"
            break
        fi
    done
    [[ -f $def ]] || { echo "vertices.sh: no $1 export list under $mingw" >&2; return 1; }
    llvm-dlltool -m i386:x86-64 -D "$1.dll" -d "$def" -l "$work/sdk-$1.lib"
}

# vertices_objects: build everything the sample's EXE links. Sets libraries.
vertices_objects() {
    local dll
    vertices_source "$work/directx/Vertices.cpp"
    # A hosted compile, as the sample expects: Clang may expand its small memset
    # and memcpy calls inline. There is no CRT, so any call left over fails to link.
    clang --target=x86_64-w64-windows-gnu -std=c++17 -O2 -nostdinc++ -fno-exceptions -fno-rtti \
        -fno-stack-protector -fno-unwind-tables -fno-asynchronous-unwind-tables \
        -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
        -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" \
        -c "$work/directx/Vertices.cpp" -o "$work/client.obj"
    "${roscc[@]}" "${rosincludes[@]}" -Wall -Wextra -Werror -c d3d9/tests/start.c -o "$work/vertices-start.obj"

    libraries=("$work/vertices-start.obj")
    for dll in user32 d3d9 kernel32; do
        vertices_sdk_library "$dll"
        libraries+=("$work/sdk-$dll.lib")
    done
}

vertices_objects
if [[ ${1:-} == --objects ]]; then return 0; fi

"$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/kernel32-fs.obj" d3d9/tests/Kernel32.fs
# The loader admits no exception directory; the rest of the image has none.
llvm-objcopy --remove-section=.pdata --remove-section=.xdata "$work/kernel32-fs.obj"
"${link[@]}" /dll /noentry /base:0x8000f00000 /def:d3d9/tests/kernel32.def /out:"$work/kernel32.dll" \
    /implib:"$work/kernel32-projection.lib" "$work/kernel32-fs.obj"
outputs+=("$work/kernel32.dll")
