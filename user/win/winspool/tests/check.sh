#!/usr/bin/env bash
# Build the guest's printproof.exe into a build.sh output, then run the same SDK consumer natively
# against the objects that are in winspool.drv. Only KERNEL32 and the system call are replaced: the
# library's requests go through shared memory to the real PrintGrant.fs, in integration.fsx. The
# pager's NtResources dispatcher and ReactOS do not run here.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: check.sh ABSOLUTE_BUILD_OUTPUT' >&2; exit 2; }
built=$1
for name in winspool.drv winspool.lib obj/transport.obj; do
    [[ -f $built/$name ]] || { echo "missing $built/$name: run build.sh first" >&2; exit 2; }
done
work=$(mktemp -d "$built/.check.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
cd "$(dirname "$0")"

sdk=$(zig env | python3 -I -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
compile() { # SOURCE OBJECT [FLAG...]
    # Freestanding, since there is no CRT: Clang must not turn loops into memset calls.
    clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -O2 -std=c23 -fms-extensions \
        -Wall -Wextra -Werror -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
        -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" -c "$1" -o "$2" "${@:3}"
}

# The guest program. Using anything else of KERNEL32 fails to link.
printf '%s\n' 'LIBRARY kernel32.dll' EXPORTS '    ExitProcess' '    GetLastError' > "$work/kernel32.def"
llvm-dlltool -m i386:x86-64 -D kernel32.dll -d "$work/kernel32.def" -l "$work/kernel32.lib"
compile consumer.c "$work/printproof.obj"
lld-link /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
    /entry:mainCRTStartup /out:"$work/printproof.exe" \
    "$work/printproof.obj" "$built/winspool.lib" "$work/kernel32.lib"
mv "$work/printproof.exe" "$built/printproof.exe"

if [[ $(uname -s) != Linux || $(uname -m) != x86_64 ]]; then
    echo 'warning: winspool consumer test NOT RUN: it needs native x86-64 Linux' >&2
    exit 77
fi

# Leave out the one object that makes the system call. It must contain nothing else, or the test
# would silently drop production code.
objects=()
system=()
for object in "$built"/obj/*.obj; do
    symbols=$(llvm-nm --defined-only --extern-only "$object" | awk 'NF >= 3 {print $NF}' | sort | xargs)
    case " $symbols " in
        ' RbtResourceCall ') system+=("$object") ;;
        *' RbtResourceCall '*) echo "$object: defines more than RbtResourceCall: $symbols" >&2; exit 1 ;;
        *) objects+=("$object") ;;
    esac
done
[[ ${#system[@]} == 1 ]] ||
    { echo "$built/obj: ${#system[@]} objects define RbtResourceCall, expected 1" >&2; exit 1; }

mailbox=-DMAILBOX=0x6000000000 # Clear of the image below and of Linux's own mappings
for name in endpoint consumer; do compile "$name.c" "$work/$name.obj" -DHOST_TEST "$mailbox"; done
# 4217: the objects import functions that endpoint.obj defines, as intended here.
# noref: section GC does not keep definitions that only a synthesized __imp_ slot points to.
lld-link /machine:x64 /subsystem:windows /nodefaultlib /fixed /nxcompat /timestamp:0 /ignore:4217 /opt:noref \
    /entry:TestMain /base:0x8000000000 /out:"$work/consumer.exe" \
    "$work/consumer.obj" "$work/endpoint.obj" "${objects[@]}"
python3 -s -B ../../dinput8/tests/flatten.py "$work/consumer.exe" "$work/consumer.image"
clang -O2 -Wall -Wextra -Werror "$mailbox" run.c -o "$work/run"

# integration.fsx limits the consumer's time. This limits dotnet itself.
timeout --kill-after=10 180 \
    dotnet fsi --quiet --nologo --exec integration.fsx "$work/run" "$work/consumer.image" "$work/mailbox"
