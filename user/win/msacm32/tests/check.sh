#!/usr/bin/env bash
# Run a Win64 consumer under Wine against the msacm32.dll and msacm32.lib of a build.sh output.
#   WINE=/private/headless/wine bash check.sh ABSOLUTE_OUT
# Its Microsoft ADPCM input is synthetic, and FFmpeg's decoder says what must come out.
#
#   WINE=/private/headless/wine bash check.sh --reference ABSOLUTE_OUT
# instead runs the portable PCM part of the consumer against Wine's own msacm32.dll. This checks the
# consumer, not our DLL.
#
# WINEPREFIX defaults to a directory in the build output. No audio device is used.
set -euo pipefail
usage() { echo "check.sh: $*" >&2; exit 2; }
reference=
if [[ ${1-} == --reference ]]; then reference=1; shift; fi
[[ $# == 1 && $1 == /* ]] || usage 'usage: check.sh [--reference] ABSOLUTE_OUT'
built=$1
for name in msacm32.dll msacm32.lib; do
    [[ -f $built/$name ]] || usage "missing $built/$name: run build.sh first"
done
# A command name, or a path from the caller's directory.
wine=${WINE:-wine}
if [[ $wine == */* && $wine != /* ]]; then wine=$PWD/$wine; fi
tools=(x86_64-w64-mingw32-gcc timeout "$wine")
[[ $reference ]] || tools+=(ffmpeg x86_64-w64-mingw32-objdump python3)
for tool in "${tools[@]}"; do
    command -v "$tool" >/dev/null || usage "$tool is missing (WINE names the Wine to use)"
done
export WINEPREFIX=${WINEPREFIX:-$built/wineprefix}
[[ $WINEPREFIX == /* ]] || usage 'WINEPREFIX must be absolute'
[[ ! $WINEPREFIX -ef ${HOME:-}/.wine ]] || usage 'WINEPREFIX must not be the default prefix'
mkdir -p "$WINEPREFIX"
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d "$built/.check.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work
mkdir "$work/run"

x86_64-w64-mingw32-gcc -std=gnu17 -O2 -Wall -Wextra -Werror -static-libgcc \
    "$here/consumer.c" "$built/msacm32.lib" -o "$work/run/consumer.exe"

if [[ $reference ]]; then
    kind=b arguments=(--reference)
else
    # Rows are "[   0] NAME", or "[   0] +base[   1]  0000 NAME" since binutils 2.39. The address table
    # also has exports without a name.
    exports=$(LC_ALL=C x86_64-w64-mingw32-objdump -p "$built/msacm32.dll" | awk '
        /^Export Address Table/ { table = "addresses"; next }
        /^\[Ordinal\/Name Pointer\] Table/ { table = "names"; next }
        !/^[ \t]*\[ *[0-9]+\]/ { table = ""; next }
        table == "addresses" { ++addresses }
        table == "names" { ++names; print $NF }
        END { if (addresses != names) print "(" addresses + 0 " addresses, " names + 0 " names)" }
    ' | LC_ALL=C sort)
    expected='acmFormatSuggest
acmStreamClose
acmStreamConvert
acmStreamOpen
acmStreamPrepareHeader
acmStreamSize
acmStreamUnprepareHeader'
    [[ $exports == "$expected" ]] || { echo "msacm32.dll: unexpected exports: $exports" >&2; exit 1; }
    echo 'PASS: exports'
    cp "$built/msacm32.dll" "$work/run/"
    kind=n arguments=()

    # fixture NAME CHANNELS BLOCK_SIZE EXPRESSIONS: 20 blocks of 500 frames
    fixture() {
        local wav=$work/run/$1.wav raw=$work/run/$1.raw
        ffmpeg -nostdin -v error -xerror -f lavfi -i "aevalsrc=$4:s=22050,atrim=end_sample=10000" \
            -map_metadata -1 -fflags +bitexact -flags:a +bitexact -threads 1 \
            -c:a adpcm_ms -block_size "$3" "$work/encoded.wav"
        # FFmpeg only encodes with predictor 0. Going through all seven changes what the blocks
        # mean, also to samples that must be clipped, but not their validity.
        python3 -I - "$work/encoded.wav" "$wav" "$2" "$3" <<'PY'
import sys
source, target, channels, size = sys.argv[1], sys.argv[2], int(sys.argv[3]), int(sys.argv[4])
with open(source, 'rb') as file:
    wav = bytearray(file.read())
start = wav.index(b'data') + 8
if int.from_bytes(wav[start - 4:start], 'little') != 20 * size:
    sys.exit(f'{source}: not 20 blocks of {size} bytes')
for block in range(20):
    for channel in range(channels):
        wav[start + block * size + channel] = (block + 3 * channel) % 7
with open(target, 'wb') as file:
    file.write(wav)
PY
        ffmpeg -nostdin -v error -xerror -threads 1 -i "$wav" -f s16le -c:a pcm_s16le "$raw"
        [[ $(stat -c %s "$raw") == $((10000 * 2 * $2)) ]] || { echo "$1.raw: FFmpeg decoded a wrong length" >&2; exit 1; }
        rm "$work/encoded.wav"
        arguments+=("$1.wav" "$1.raw")
    }
    left='0.6*sin(2*PI*440*t)+0.35*sin(2*PI*(200+4000*t)*t)'
    right='0.8*sin(2*PI*(3000-2500*t)*t)*sin(2*PI*3*t)'
    fixture mono 1 256 "$left"
    fixture stereo 2 512 "$left|$right"
fi

# The last override of a DLL counts. Without mscoree and mshtml, a new prefix does not offer to install
# Mono and Gecko. Without its drivers, Wine cannot reach an audio device.
export WINEDLLOVERRIDES="mscoree,mshtml,winemenubuilder.exe=;${WINEDLLOVERRIDES:+$WINEDLLOVERRIDES;}winealsa.drv,winepulse.drv,wineoss.drv,winemidi.drv,winemac.drv=;msacm32=$kind"
export WINEDEBUG=${WINEDEBUG:--all}
unset DISPLAY WAYLAND_DISPLAY
cd "$work/run"
status=0
timeout -k 5 300 "$wine" ./consumer.exe "${arguments[@]}" </dev/null || status=$?
[[ $status == 0 ]] || echo "FAIL: consumer.exe exited with status $status (1: failed check, 2: wrong DLL, 124: timeout, others: crash or Wine itself)" >&2
exit "$status"
