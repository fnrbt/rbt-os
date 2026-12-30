#!/usr/bin/env bash
# Usage: RBT_NT_CACHE=/abs/cache bash test.sh ABSOLUTE_OUT
# OUT holds the built and published NT environment, including kernel32.lib. Static
# checks and a host build only: no guest, no Wine. Writes nothing outside OUT, where
# it leaves avi_reader.dll and, for combined.py, avi_reader.obj. Needs what user/win/avifil32/build.sh needs, minus RBTC.
set -euo pipefail
unset CDPATH

[[ $# -eq 1 && $1 == /* && -d $1 ]] || { echo 'usage: test.sh ABSOLUTE_OUT' >&2; exit 2; }
[[ ${RBT_NT_CACHE:-} == /* ]] || { echo 'test.sh: RBT_NT_CACHE must be an absolute path' >&2; exit 2; }
out=$1
here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
consumer=$here/../../win/avifil32/avifil32.c

export PYTHONPATH="$RBT_NT_CACHE/pefile.whl:$here"
export RBT_ENGINE_CACHE="$RBT_NT_CACHE/engine-amd64" RBT_NT_DESKTOP_SPLIT=1
unset NT_CAPDLLS

rm -f -- "$out/avi_reader.dll" "$out/avi_reader.obj"
work=$(mktemp -d "$out/.nt-test.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global

/usr/bin/python3 -B "$here/closure_test.py" "$out"

# The SDK headers and compiler flags are those of user/win/avifil32/build.sh.
if command -v zig >/dev/null; then
    sdk=$(zig env | /usr/bin/python3 -I -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
    headers=(-isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any")
else
    headers=(-isystem /usr/x86_64-w64-mingw32/include)
fi

# The existing consumer's includes and read_all, unchanged except for its visibility.
sed -n -e '1,/^#include <vfw\.h>/p' \
    -e '/^static HRESULT read_all(/,/^}/{s/^static //;p;}' "$consumer" |
    clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -O2 -ffunction-sections -fdata-sections \
        -fms-extensions -fwrapv -std=c2x -Wall -Wextra -Werror \
        -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 "${headers[@]}" -funwind-tables -x c -c - -o "$work/avi_reader.obj"

# Only our published import library is linked, so any other import is an error.
lld-link /dll /noentry /machine:x64 /timestamp:0 /nodefaultlib /export:read_all \
    /out:"$work/avi_reader.dll" /implib:"$work/avi_reader.lib" "$work/avi_reader.obj" "$out/kernel32.lib"
mv -- "$work/avi_reader.dll" "$work/avi_reader.obj" "$out/"

/usr/bin/python3 -B "$here/files/abi_test.py" "$out"
