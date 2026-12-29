#!/usr/bin/env bash
# animate.sh ABSOLUTE_COMCTL32_DLL ABSOLUTE_WINMM_DLL: run animate.c with the pinned ReactOS
# comctl32.dll, on Wine's winmm.dll and then on the given winmm.dll.
# WINE is a command name or an absolute path (default: wine). WINEPREFIX must name an existing
# private prefix. WINESERVER is passed through to Wine. Work goes in a unique directory in TMPDIR.
set -euo pipefail
die() { echo "animate.sh: $*" >&2; exit 2; }
[[ $# == 2 && $1 == /* && $2 == /* ]] || die 'usage: animate.sh ABSOLUTE_COMCTL32_DLL ABSOLUTE_WINMM_DLL'
comctl32=$1 winmm=$2
comctl32_sha256=32f1d5a70e36449c103739c984b4a31bb2364ab2f6d23e649e88919576d57508
wine=${WINE:-wine}
prefix=${WINEPREFIX:-}
tmp=${TMPDIR:-/tmp}
[[ -f $comctl32 ]] || die "missing $comctl32"
[[ -f $winmm ]] || die "missing $winmm"
[[ $wine != */* || $wine == /* ]] || die 'WINE must be a name or an absolute path'
command -v "$wine" >/dev/null || die "missing $wine"
[[ $prefix == /* && -d $prefix ]] || die 'WINEPREFIX must be an existing absolute directory'
[[ -z ${HOME:-} || $(realpath "$prefix") != "$(realpath -m "$HOME/.wine")" ]] || die 'WINEPREFIX must not be ~/.wine'
[[ $tmp == /* ]] || die 'TMPDIR must be absolute'
export WINEPREFIX=$prefix WINEDEBUG=-all
unset DISPLAY WAYLAND_DISPLAY
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
work=$(mktemp -d "$tmp/animate.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT

# Hash the private copies, so that the checked bytes are the ones that run.
mkdir "$work"/{build,builtin,custom}
cp -- "$comctl32" "$work/builtin/comctl32.dll"
cp -- "$winmm" "$work/custom/winmm.dll"
actual=$(sha256sum < "$work/builtin/comctl32.dll")
actual=${actual%% *}
winmm_sha256=$(sha256sum < "$work/custom/winmm.dll")
echo "comctl32.dll sha256 $actual"
echo "winmm.dll sha256 ${winmm_sha256%% *}"
[[ $actual == "$comctl32_sha256" ]] || die "comctl32.dll is not the pinned $comctl32_sha256"

python3 -I - "$work/build" <<'PY'
import struct
import sys
from pathlib import Path

WIDTH, HEIGHT, FRAMES, USEC = 5, 3, 3, 100000


def chunk(tag, data):
    return tag + struct.pack("<I", len(data)) + data + b"\0" * (len(data) & 1)


def group(tag, kind, *parts):
    return chunk(tag, kind + b"".join(parts))


def frame(k, f):
    data = bytearray()
    for y in reversed(range(HEIGHT)):  # A positive height stores the bottom row first.
        for x in range(WIDTH):
            data += bytes((201 - 23 * f - 13 * x - 17 * k,
                           31 + 53 * k + 9 * y + 7 * f,
                           17 + 43 * f + 11 * x + 3 * y))
        data.append(0xA5)  # Nonzero row padding must never be displayed.
    return bytes(data)


def avi(k):
    frames = [frame(k, f) for f in range(FRAMES)]
    size = len(frames[0])
    avih = struct.pack("<14I", USEC, size * 1000000 // USEC, 0, 0, FRAMES, 0, 1, size,
                       WIDTH, HEIGHT, 0, 0, 0, 0)
    strh = struct.pack("<4s4sIHH8I4h", b"vids", b"DIB ", 0, 0, 0,
                       0, USEC, 1000000, 0, FRAMES, size, 0xFFFFFFFF, size,
                       0, 0, WIDTH, HEIGHT)
    strf = struct.pack("<IiiHHIIiiII", 40, WIDTH, HEIGHT, 1, 24, 0, size, 0, 0, 0, 0)
    assert (len(avih), len(strh), len(strf), size) == (56, 56, 40, 48)
    return group(b"RIFF", b"AVI ",
                 group(b"LIST", b"hdrl", chunk(b"avih", avih),
                       group(b"LIST", b"strl", chunk(b"strh", strh), chunk(b"strf", strf)),
                       chunk(b"JUNK", b"\x5a" * 7)),
                 chunk(b"JUNK", b"\xc3" * 13),
                 group(b"LIST", b"movi", *(chunk(b"00db", data) for data in frames)))


out = Path(sys.argv[1])
(out / "resource.avi").write_bytes(avi(0))
(out / "synthetic.avi").write_bytes(avi(1))
(out / "animate.rc").write_text('101 AVI "resource.avi"\n')
PY

(
    cd "$work/build"
    export TMPDIR=$work/build
    x86_64-w64-mingw32-windres -O coff animate.rc animate.res.o
    x86_64-w64-mingw32-gcc -std=gnu17 -O2 -Wall -Wextra -Werror -DUNICODE -D_UNICODE -static-libgcc \
        "$here/animate.c" animate.res.o -lcomctl32 -lgdi32 -luser32 -o animate.exe
)
cp "$work/builtin/comctl32.dll" "$work/custom/"
for dir in builtin custom; do
    cp "$work/build/animate.exe" "$work/build/synthetic.avi" "$work/$dir/"
done

failed=0
# run builtin|custom WINMM_LOAD_ORDER SECONDS
run() {
    local status=0 off=mscoree,mshtml,winedbg.exe,winealsa.drv,wineoss.drv,winepulse.drv
    (cd "$work/$1" && WINEDLLOVERRIDES="$off=;comctl32=n;winmm=$2" \
        timeout -k 5 "$3" "$wine" ./animate.exe "$1" </dev/null) || status=$?
    echo "$1: exit $status"
    [[ $status == 0 ]] || failed=1
}
run builtin b 180 # Wine may have to update the prefix first.
run custom n 60
exit "$failed"
