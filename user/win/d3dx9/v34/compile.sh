#!/usr/bin/env bash
# The HLSL compiler behind D3DXCompileShader: vkd3d-shader 2.2, linked statically into d3dx9_34.dll.
# build.sh's --compile sources this file. Nothing is downloaded, installed or cached. The inputs are
#
#   vkd3d 2.2, LGPL 2.1 or later, by the authors in its AUTHORS file
#     https://dl.winehq.org/vkd3d/source/vkd3d-2.2.tar.xz
#   SPIRV-Headers 1.4.309.0, MIT, by The Khronos Group; only two headers are used
#     https://archive.ubuntu.com/ubuntu/pool/universe/s/spirv-headers/spirv-headers_1.6.1+1.4.309.0-1~ubuntu0.24.04.2_all.deb
#     dpkg-deb -x spirv-headers_*.deb /absolute/headers
#
# and MinGW-w64's static libraries, of which small C runtime helpers are linked in.
# Needs bison and flex, besides what build.sh needs.
#
# To relink the DLL with a modified vkd3d-shader, as the LGPL provides for, run the copy of this file in
# the d3dx9_34-relink directory of a --compile build. The objects of the rest of the DLL are there too.
#   VKD3D_SOURCE=/absolute/modified/vkd3d-2.2 VKD3D_SPIRV_INCLUDE=/absolute/headers/usr/include \
#       bash d3dx9_34-relink/compile.sh ABSOLUTE_OUT
# VKD3D_SOURCE is only read. It must be like the unpacked archive, without the results of a build.
set -euo pipefail

# Copy the two SPIR-V headers to the build directory $1, so that nothing else there can be included.
copy_spirv_headers() {
    mkdir -p "$1/spirv/unified1"
    cp "$VKD3D_SPIRV_INCLUDE"/spirv/unified1/{spirv.h,GLSL.std.450.h} "$1/spirv/unified1/"
}

# Verify the pinned inputs. Leave the source in $1/vkd3d-2.2, and the SPIR-V headers in the build directory $2.
unpack_vkd3d() {
    copy_spirv_headers "$2"
    sha256sum --check --quiet - <<EOF
6f8cdbfc52e36eb74ab6aff42b1e958c3d9af912ab8f23d16d63711f2bab051b  $VKD3D_ARCHIVE
11356988137205582c030435c29a9606b4a13f2d03955ffbdec52de9f9a9ef0a  $2/spirv/unified1/spirv.h
8bca15bf3e149e5927e366adfe048c00535273e81dd21e3f0f0bc1f58fd9f293  $2/spirv/unified1/GLSL.std.450.h
EOF
    tar -xJ -C "$1" <"$VKD3D_ARCHIVE"
}

# This replaces the results of upstream's configure. No upstream file is changed: where the DLL has to
# behave differently, macros do it.
write_vkd3d_config() {
    echo '#define VKD3D_VCS_ID ""' >"$1/vkd3d_version.h"
    cat >"$1/config.h" <<'EOF'
#define PACKAGE_NAME "vkd3d"
#define PACKAGE_VERSION "2.2"
#define PACKAGE_STRING "vkd3d 2.2"
#define HAVE_BUILTIN_ADD_OVERFLOW 1
#define HAVE_BUILTIN_CLZ 1
#define HAVE_BUILTIN_CTZ 1
#define HAVE_BUILTIN_POPCOUNT 1
#define HAVE_SYNC_ADD_AND_FETCH 1
#define HAVE_SYNC_BOOL_COMPARE_AND_SWAP 1
#define HAVE_ATOMIC_EXCHANGE_N 1
#define HAVE_SPIRV_UNIFIED1_SPIRV_H 1
#define HAVE_SPIRV_UNIFIED1_GLSL_STD_450_H 1

#include <locale.h>
#include <stdlib.h>
#ifdef _UCRT
#error "MinGW-w64 must default to msvcrt.dll"
#endif

/* MinGW-w64's stdlib.h defines strtod as __strtod, libmingwex's own version. The locks of its dtoa code
 * need atexit, and so the CRT startup code, which this DLL does not link. Use the plain strtod that
 * msvcrt.dll exports; stdlib.h declares it before that macro. */
#undef strtod

/* The msvcrt.dll of NT 5.2 has neither _strtod_l nor locale objects, and MinGW-w64 would look for the
 * latter with GetProcAddress. Without HAVE__STRTOD_L, upstream falls back to strtof and never uses the
 * locale. That DLL has no strtof either; like _strtod_l, this rounds twice. The decimal point is that of
 * the process's C locale. */
#define _create_locale(category, name) NULL
#define _free_locale(locale) ((void)0)
#define strtof(string, end) ((float)strtod(string, end))

/* Ignore the environment: VKD3D_SHADER_DUMP_PATH, which writes files, VKD3D_SHADER_CONFIG and
 * VKD3D_SHADER_DEBUG. */
#define getenv(name) ((char *)NULL)

/* Remove tracing. Upstream's VKD3D_NO_TRACE_MESSAGES defines TRACE_(ch, args...), which does not compile
 * with the TRACE_(ch)(args...) of hlsl_codegen.c. vkd3d_common.h keeps definitions made before it. */
#define TRACE(...) ((void)0)
#define TRACE_(ch) TRACE
#define TRACE_ON() 0
#define TRACE_ON_(ch) 0
#define TRACE_TEXT(...) ((void)0)
#define TRACE_TEXT_(...) ((void)0)
EOF
}

# Compile vkd3d-shader from the source $1 in the build directory $2, which has the SPIR-V headers. Set
# vkd3d_link to what the linker needs for it, and for the export, besides the object of compile.c.
build_vkd3d() {
    local source=$1 dir=$2 shader=$1/libs/vkd3d-shader name file object flags
    local -x TMPDIR=$dir
    write_vkd3d_config "$dir"
    for name in hlsl preproc; do
        bison -d -o "$dir/$name.tab.c" "$shader/$name.y"
        flex -o "$dir/$name.yy.c" "$shader/$name.l"
    done

    # An empty dllexport keeps upstream's API out of the DLL's exports. The VKD3D_NO_ macros remove
    # internal logging, not the compiler's messages. config.h does so for tracing; -include puts it before
    # everything else in every file.
    local cc=(clang --target=x86_64-w64-windows-gnu -std=gnu99 -O1 -ffunction-sections -fdata-sections
              -fno-common -fno-ident -fno-stack-protector -U_FORTIFY_SOURCE
              -D_WIN32_WINNT=0x0600 -D__USE_MINGW_ANSI_STDIO=0 -Ddllexport=
              -DLIBVKD3D_SHADER_SOURCE -DVKD3D_DEBUG_ENV=VKD3D_SHADER_DEBUG
              -DVKD3D_NO_DEBUG_MESSAGES -DVKD3D_NO_ERROR_MESSAGES
              -include "$dir/config.h" -I"$dir" -I"$source/include" -I"$source/include/private" -I"$shader")
    vkd3d_link=(/export:D3DXCompileShader /opt:ref)
    for file in "$shader"/{checksum,d3d_asm,d3dbc,dxbc,dxil,fx,glsl,hlsl,hlsl_codegen,hlsl_constant_ops}.c \
            "$shader"/{ir,msl,spirv,tpf,vkd3d_shader_main}.c "$dir"/{hlsl,preproc}.{tab,yy}.c \
            "$source"/libs/vkd3d-common/{debug,memory,string}.c; do
        flags=()
        # Upstream's #warning is about the strtof above.
        [[ $file != */vkd3d_shader_main.c ]] || flags=('-Wno-#warnings')
        object=$dir/$(basename "$file" .c).obj
        "${cc[@]}" "${flags[@]}" -c "$file" -o "$object"
        vkd3d_link+=("$object")
    done

    # All that debug.c names of KERNEL32; anything else fails to link. Only GetCurrentThreadId is expected to
    # be imported, as /opt:ref drops the unused vkd3d_set_thread_name with the others.
    cat >"$dir/kernel32.def" <<'EOF'
LIBRARY kernel32.dll
EXPORTS
    FreeLibrary
    GetCurrentThread
    GetCurrentThreadId
    GetProcAddress
    InitOnceExecuteOnce
    LoadLibraryA
    MultiByteToWideChar
EOF
    lld-link /lib /def:"$dir/kernel32.def" /machine:x64 /out:"$dir/kernel32.lib"
    vkd3d_link+=("$dir/kernel32.lib")

    # The import library of msvcrt.dll, and static helpers that need no startup code
    for name in msvcrt mingwex mingw32 moldname gcc; do
        file=$("${cc[@]}" -print-file-name="lib$name.a")
        [[ $file == /* && -f $file ]] || { echo "compile.sh: clang does not find MinGW-w64's lib$name.a" >&2; return 1; }
        vkd3d_link+=("$file")
    done
}

# Leave the licenses and notices of the source $1 and of the headers in the build directory $2 in $3.
save_vkd3d_notices() {
    local file
    mkdir -p "$3"
    cp "$1"/{COPYING,LICENSE,AUTHORS} "$3/"
    # The first comment of each file is Khronos' notice. Upstream generated spirv_grammar.h from their grammar.
    for file in "$2"/spirv/unified1/{spirv.h,GLSL.std.450.h} "$1/include/private/spirv_grammar.h"; do
        echo "${file##*/}:"
        sed '/\*\//q' "$file"
    done >"$3/SPIRV-NOTICES"
}

if [[ ${BASH_SOURCE[0]} == "$0" ]]; then
    here=$(cd "$(dirname "$0")" && pwd)
    [[ $# == 1 && $1 == /* && ${VKD3D_SOURCE:-} == /* && ${VKD3D_SPIRV_INCLUDE:-} == /* ]] ||
        { echo 'usage: VKD3D_SOURCE=/... VKD3D_SPIRV_INCLUDE=/... compile.sh ABSOLUTE_OUT' >&2; exit 2; }
    [[ -f $here/compile-abi.obj ]] ||
        { echo 'compile.sh: run the copy in the d3dx9_34-relink directory of a --compile build' >&2; exit 2; }
    source "$here/build.sh"
    mkdir -p "$1"
    work=$(mktemp -d "$1/.d3dx9_34.XXXXXXXX")
    trap 'rm -rf "$work"' EXIT
    copy_spirv_headers "$work/vkd3d"
    build_vkd3d "$VKD3D_SOURCE" "$work/vkd3d"
    link_d3dx9_34 "$here" "$work" "$here/compile-abi.obj" "${vkd3d_link[@]}"
    save_vkd3d_notices "$VKD3D_SOURCE" "$work/vkd3d" "$1/d3dx9_34-licenses"
    mv "$work"/d3dx9_34.{dll,lib} "$1/"
fi
