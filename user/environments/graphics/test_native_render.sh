#!/usr/bin/env bash
# Links the unmodified NativeRender.fs with thin test exports and runs its native tests.
# usage: RBTC=/absolute/rbtc RBT_GPU_SRC=/absolute/rbt-gpu/src test_native_render.sh
set -euo pipefail
umask 077

fail() { echo "test_native_render.sh: $*" >&2; exit 2; }

[[ $# -eq 0 ]] || fail "usage: test_native_render.sh"
[[ ${RBTC:-} == /* && -f $RBTC && -x $RBTC ]] || fail "RBTC must be an absolute executable path"
[[ ${RBT_GPU_SRC:-} == /* && -d $RBT_GPU_SRC ]] || fail "RBT_GPU_SRC must be an absolute directory"
here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
ring_header=$here/../../dotnet-pal/rbt_ring.h
pal_source=$here/../../dotnet-pal/rbt_pal.c
cap_rpc=$here/../../../os/cap_rpc.fs
for input in "$here/NativeRender.fs" "$here/test_native_render.fsx" "$ring_header" "$pal_source" "$cap_rpc"; do
    [[ -f $input ]] || fail "missing $input"
done

temp_root=${TMPDIR:-/tmp}
[[ $temp_root == /* && -d $temp_root ]] || fail "TMPDIR must be an absolute directory"
work=$(mktemp -d -- "$temp_root/native-render.XXXXXXXXXX")
trap 'rm -rf -- "$work"' EXIT

# Keep tool state and temporaries inside the private directory.
mkdir -- "$work/tmp" "$work/home"
export TMPDIR=$work/tmp DOTNET_CLI_HOME=$work/home DOTNET_PROCESSOR_COUNT=1
export DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1

# The only C inputs are the existing header and PAL source, both unmodified.
# The header's static inline syscall leaf is made linkable.
gcc -x c -std=c11 -O2 -ffreestanding -fno-stack-protector -mno-red-zone -fPIC \
    -fkeep-static-functions -ffunction-sections -c "$ring_header" -o "$work/ring.o"
objcopy --globalize-symbol=rbt_pal_ring_syscall "$work/ring.o"
# Supplies rbt_pal_chan_send/recv. The tests never reach them: ring login fails first.
gcc -std=c11 -O2 -ffreestanding -ffunction-sections -fdata-sections -fvisibility=hidden \
    -fno-stack-protector -mno-red-zone -fPIC -c "$pal_source" -o "$work/pal.o"

cat > "$work/TestEntry.fs" <<'FSHARP'
module TestEntry

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "test_connect")>]
let testConnect (privatePage: int64) : int64 =
    NativeRender.connect privatePage

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "test_close")>]
let testClose () : int64 =
    NativeRender.close ()
    0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "test_submit")>]
let testSubmit (envelope: int64) (length: int64) (readback: int64) (capacity: int64) : int64 =
    NativeRender.submit envelope length readback capacity

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "test_buffers")>]
let testBuffers (page: int64) (envelope: int64) (length: int64) (readback: int64) (capacity: int64) : int64 =
    if NativeRender.validBuffers page envelope length readback capacity then 1L else 0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "test_write")>]
let testWrite (slot: int64) (serial: int64) (envelope: int64) (length: int64) (ticket: int64) : int64 =
    NativeRender.writeRequest slot serial envelope length ticket
    0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "test_reply")>]
let testReply (tag: int64) (length: int64) (reserved: int64) (serial: int64) (expected: int64) : int64 =
    if NativeRender.validReply tag length reserved serial expected then 1L else 0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "test_result")>]
let testResult (kind: int64) (backend: int64) (value: int64) (ticket: int64) (knownBackend: int64) (capacity: int64) : int64 =
    NativeRender.replyResult kind backend value ticket knownBackend capacity

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "test_window_request")>]
let testWindowRequest (frame: int64) (request: int64) (target: int64) : int64 =
    NativeRender.windowRequest frame request target

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "test_window_reply")>]
let testWindowReply (frame: int64) (count: int64) (tag: int64) (expected: int64) (target: int64) : int64 =
    NativeRender.windowReply frame count tag expected target

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "test_image")>]
let testImage (backend: int64) (kind: int64) (value: int64) (ticket: int64) (knownBackend: int64) (previous: int64) : int64 =
    NativeRender.imageResult backend kind value ticket knownBackend previous

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "test_backend")>]
let testBackend () : int64 =
    NativeRender.observedBackend ()

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "test_width")>]
let testWidth () : int64 =
    int64 (NativeRender.presentWidth ())

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "test_height")>]
let testHeight () : int64 =
    int64 (NativeRender.presentHeight ())
FSHARP

printf '%s\n' "$here/NativeRender.fs" "$work/TestEntry.fs" > "$work/sources.txt"
"$RBTC" --shared --no-heap --target x86_64-linux --emit-obj \
    --sources-from "$work/sources.txt" -o "$work/test.o"

# -z defs turns any runtime dependency beyond the syscall leaf and PAL into a link error.
gcc -nostdlib -shared -Wl,-Bsymbolic,--gc-sections,-z,defs,-z,noexecstack \
    "$work/test.o" "$work/ring.o" "$work/pal.o" -o "$work/test.so"

# Not exec'd, so the cleanup trap still runs.
dotnet fsi --quiet --exec --define:HOST_TEST -I:"$RBT_GPU_SRC" "$here/test_native_render.fsx" "$work/test.so"
