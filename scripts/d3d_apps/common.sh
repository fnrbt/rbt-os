# shellcheck shell=bash
# Shared by textures.sh and nuklear.sh, which source this with OUTDIR as $1.
#
# Setup: source the toolchain environment (Zig 0.13 MinGW SDK, LLVM 21, dotnet)
# and export REACTOS_MODULE_CACHE=/absolute/cache; see user/win/build-client.sh.
#
#   bash scripts/d3d_apps/{textures or nuklear}.sh OUTDIR
#       builds the guest and runs the native probe.
#   BUILD_ONLY=1 bash scripts/d3d_apps/{textures or nuklear}.sh OUTDIR
#       emits the guest and objects only.
#
# After a successful Present and a clean trace, OUTDIR/capture/frames is the
# FRAMES input to: scripts/d3d_diff/run.sh FRAMES MANIFEST.json OUTDIR
# On API errors, expect a nonzero exit and trace diagnostics, with no clean frames.
set -euo pipefail

here=$(dirname -- "$(realpath -- "${BASH_SOURCE[0]}")")
out=${1:?usage: bash ${0##*/} OUTDIR}
mkdir -p -- "$out/lib"
out=$(realpath -- "$out")

# `zig env` prints JSON or ZON depending on the Zig version.
sdk=$(zig env | sed -nE 's/^[[:space:]]*"?\.?lib_dir"?[[:space:]]*[:=][[:space:]]*"([^"]*)".*/\1/p')
[[ -n $sdk ]] || { echo "common.sh: no lib_dir in zig env" >&2; exit 1; }
sdk=$(realpath -- "$sdk/libc/include")
mingw=${sdk%/include}/mingw

wincc=(
    clang --target=x86_64-w64-windows-gnu -O2
    -fno-stack-protector -fno-unwind-tables -fno-asynchronous-unwind-tables
    -ffunction-sections -fdata-sections
    -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601
    -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any"
)

# fetch URL SHA256 DEST
fetch() {
    local url=$1 sha=$2 dest=$3
    if [[ -f $dest ]] && sha256sum --check --status <<<"$sha  $dest"; then
        return 0
    fi
    mkdir -p -- "$(dirname -- "$dest")" || return
    curl -fsSL --retry 3 -o "$dest.part" --url "$url" || return
    if ! sha256sum --check --status <<<"$sha  $dest.part"; then
        echo "fetch: SHA-256 mismatch: $url" >&2
        rm -f -- "$dest.part"
        return 1
    fi
    mv -f -- "$dest.part" "$dest"
}

# Zig ships no msvcrt definition. List only the names the guests import: one
# that msvcrt.dll does not export links, then fails at load.
msvcrt_def() {
    echo EXPORTS
    printf '%s\n' \
        __iob_func _localtime64 _time64 _vsnprintf acos ceilf cos cosf fclose \
        floorf fmod fopen fread free fseek ftell fwrite malloc memcpy memmove \
        memset pow qsort sin sinf sprintf sqrt sqrtf strlen
}

for dll in user32 kernel32 msvcrt d3d9 winmm; do
    def=$out/lib/$dll.def
    if [[ $dll == msvcrt ]]; then
        msvcrt_def >"$def"
    elif [[ -f $mingw/lib-common/$dll.def ]]; then
        cp -- "$mingw/lib-common/$dll.def" "$def"
    elif [[ -f $mingw/lib-common/$dll.def.in ]]; then
        clang -E -P -w -undef -x c -DDEF_X64 -I "$mingw/def-include" \
            "$mingw/lib-common/$dll.def.in" -o "$def"
    else
        echo "common.sh: no $dll definition in $mingw/lib-common" >&2
        exit 1
    fi
    llvm-dlltool -m i386:x86-64 -D "$dll.dll" -d "$def" -l "$out/lib/$dll.lib"
done
unset dll def

# guest NAME ENTRY OBJ...: link $out/NAME.exe, without CRT startup.
guest() {
    local name=$1 entry=$2
    shift 2
    lld-link /nologo /machine:x64 /dynamicbase /subsystem:windows /nodefaultlib \
        /timestamp:0 "/entry:$entry" "/out:$out/$name.exe" "$@" \
        "$out"/lib/{user32,kernel32,msvcrt,d3d9,winmm}.lib
}

# capture SAMPLE_OBJ [OBJ...]: run RunSample(HWND) on the host, producing
# $out/capture/frames. A copy of SAMPLE_OBJ calls Direct3DCreate9 through trace.c.
capture() {
    llvm-objcopy --redefine-sym Direct3DCreate9=TraceDirect3DCreate9 \
        "$1" "$out/traced.obj" || return
    shift
    bash "$here/../d3d_diff/capture.sh" "$here/trace.c" "$out/capture" \
        "$out/traced.obj" "$@"
}
