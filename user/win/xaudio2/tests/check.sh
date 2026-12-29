#!/usr/bin/env bash
# Run consumer.c and proof.c natively against the objects of a build.sh output, the same ones that
# are in xaudio2_7.dll, on top of the real ../../wave/winmm.c and Wave.fs. KERNEL32 and the device
# are simulated (../../wave/tests/host), as are the registry and COM (system.c), so this proves
# neither ReactOS's side nor the PE import tables.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: check.sh ABSOLUTE_OUT' >&2; exit 2; }
if [[ $(uname -s) != Linux || $(uname -m) != x86_64 ]]; then
    echo 'warning: XAudio2 consumer test NOT RUN: it needs native x86-64 Linux' >&2
    exit 77
fi
# RBTC overrides the F# compiler: a command name, or a path from the caller's directory.
rbtc=${RBTC:-}
if [[ $rbtc == */* && $rbtc != /* ]]; then rbtc=$PWD/$rbtc; fi
built=$1
for name in obj/xaudio2-abi.obj obj/xaudio2-fs.obj; do
    [[ -f $built/$name ]] || { echo "missing $built/$name: run build.sh first" >&2; exit 2; }
done
work=$(mktemp -d "$built/.check.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
cd "$(dirname "$0")"
rbtc=${rbtc:-$PWD/../../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}

sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
# compile SOURCE NAME [OPTION...]
compile() {
    # Freestanding, since there is no CRT: Clang must not turn loops into memset calls.
    clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-builtin -fno-stack-protector -O2 -fms-extensions -fwrapv \
        -std=c23 -Wall -Wextra -Werror -Wno-inconsistent-dllimport -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
        -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" -c "$1" -o "$work/$2.obj" "${@:3}"
}
jobs=()
compile consumer.c consumer & jobs+=($!)
compile proof.c proof & jobs+=($!)
compile native.c native & jobs+=($!)
compile system.c system & jobs+=($!)
compile ../../dsound/tests/bridge.c bridge & jobs+=($!)
# As in ../../wave/build.sh, except that xaudio2_7.dll's DllMain is in the same image.
compile ../../wave/winmm.c winmm -DUNICODE -D_UNICODE -DDllMain=WaveDllMain & jobs+=($!)
"$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/wave.obj" ../../wave/Wave.fs & jobs+=($!)
"${CC:-cc}" -std=gnu23 -O1 -g -fshort-wchar -pthread -Wall -Wextra -Werror -I../../wave/tests/host \
    ../../dsound/tests/runner.c ../../wave/tests/host/kernel32.c -o "$work/runner" & jobs+=($!)
for job in "${jobs[@]}"; do wait "$job"; done

# image NAME ENTRY OBJECT...
image() {
    local name=$1 entry=$2 objects=()
    shift 2
    for object in "$@" system bridge winmm wave; do objects+=("$work/$object.obj"); done
    # 4217: the objects import functions that others here define, as intended.
    # noref: as in ../../dinput8/tests/check.sh, section GC would drop what the imports point to.
    lld-link /machine:x64 /subsystem:windows /nodefaultlib /fixed /nxcompat /timestamp:0 /ignore:4217 /opt:noref \
        /entry:"$entry" /base:0x8000000000 /out:"$work/$name.exe" "${objects[@]}" "$built"/obj/xaudio2-{abi,fs}.obj
    python3 -s -B ../../dinput8/tests/flatten.py "$work/$name.exe" "$work/$name.image"
}
image consumer TestMain consumer
image proof NativeMain native proof
image missing MissingMain native proof

# run IMAGE SOURCE
run() {
    local status=0
    timeout -s KILL 120 "$work/runner" "$work/$1.image" "$2" || status=$?
    case $status in
        0|1|2) ;; # The runner already explained these.
        134) echo "$2: aborted: a KERNEL32 or device call that the real system would not survive" >&2 ;;
        137) echo "$2: timed out" >&2 ;;
        139) echo "$2: memory fault, perhaps past the end of a heap block or after its release" >&2 ;;
        *) echo "$2: exited with status $status" >&2 ;;
    esac
    return "$status"
}
run consumer consumer.c 3>/dev/null & consumer=$!
run missing proof.c 3>/dev/null & missing=$!
run proof proof.c 3>"$work/proof.pcm" & proof=$!
status=0
wait "$consumer" || status=$?
wait "$missing" || status=$?
wait "$proof" || status=$?
((status == 0)) || exit "$status"
python3 -I - "$work/proof.pcm" "$work/proof.wav" <<'PY'
import sys, wave
with open(sys.argv[1], 'rb') as pcm, wave.open(sys.argv[2], 'wb') as sound:
    sound.setparams((2, 2, 48000, 0, 'NONE', 'not compressed'))
    sound.writeframes(pcm.read())
PY
python3 -IB ../../wave/tests/capture.py --check "$work/proof.wav"
