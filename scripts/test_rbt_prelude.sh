#!/usr/bin/env bash
# Check F# int32 signatures and require pinned RBTC to link a probe using the
# machine intrinsics and the real raw-overlay contract.
set -eu -o pipefail
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
B="$R/tools/build/b"
P=$R/os/rbt_prelude.fs
mkdir -p "$R/.cache"
W=$(mktemp -d "$R/.cache/rbtprelude.XXXXXX")
trap 'rm -rf "$W"' EXIT

# Type-check with the int32 signature rules.
cat > "$W/probe.fsx" <<EOF
#load "$P"
open Prelude
let addr8 : int64 -> int = ptrRead8
let addr16 : int64 -> int = ptrRead16
let addr32 : int64 -> int = ptrRead32
let addr64 : int64 -> int64 = ptrRead64
let w8 : int64 -> int -> unit = ptrWrite8
let w32 : int64 -> int -> unit = ptrWrite32
let w64 : int64 -> int64 -> unit = ptrWrite64
let r32off : int64 -> int -> int = ptrRead32Off
let r32idx : int64 -> int -> int -> int -> int = ptrRead32Idx
let w32idx : int64 -> int -> int -> int -> int -> unit = ptrWrite32Idx
let pin : int -> int = portIn8
let pout : int -> int -> unit = portOut32
let tsc : unit -> int64 = cpuRdtsc
let cr3 : unit -> int64 = cpuReadCr3
let wcr4 : int64 -> unit = cpuWriteCr4
let msr : int -> int64 = cpuReadMsr
let wmsr : int -> int64 -> unit = cpuWriteMsr
let cpuid : int -> int = cpuCpuid
let xchg : int64 -> int64 -> int64 = cpuXchg64
let flush : int64 -> unit = cpuClflush
let idt : int64 -> unit = cpuLidt
let ltr : int -> unit = cpuLtr
let copyWords : int64 -> int64 -> int -> unit = memCopyWords
let fill32 : int64 -> int -> int -> unit = memFill32
let or64 : int64 -> int64 -> unit = cpuOr64
let oaddr : string -> int64 = objAddr
let sw : int64 -> int64 -> int64 -> unit = processSwitch
let ctxR : int -> int64 = ctxRead64
let ctxW : int -> int64 -> unit = ctxWrite64
let call1 : int64 -> int64 -> int64 = callClosure1
let vmw : int -> int64 -> int = cpuVmwrite
let vmr : int -> int64 = cpuVmread
let vmxon : int64 -> int = cpuVmxon
let svm : int64 -> int64 -> unit = cpuVmrunRegs
let hash : int -> int64 -> int64 -> int -> int -> int = cryptoHash
let gcm : int64 -> int64 -> int -> int64 -> int -> int64 -> int64 -> int -> int64 -> int -> int -> int = cryptoAesGcmEncrypt
[<Struct>]
type ProbeOverlay = { mutable A: int; [<Bits 4>] mutable B: int }
let overlay : int64 -> ProbeOverlay = structAt<ProbeOverlay>
let overlaySize : unit -> int = overlaySizeOf<ProbeOverlay>
let u8len : string -> int64 = strUtf8Length
let u8enc : string -> int64 -> int64 -> int64 = strUtf8Encode
let u8dec : int64 -> int64 -> string = strFromUtf8
let charAt : string -> int -> int = strCharUnchecked
let pEntry : unit -> int64 = procEntryAddr
let cEntry : unit -> int64 = closureEntryAddr
let thunk : int64 -> int64 -> unit = closureThunkWrite
let raw1 : int64 -> int64 -> int64 = rtCallRaw1
let raw2 : int64 -> int64 -> int64 -> int64 = rtCallRaw2
let raw3 : int64 -> int64 -> int64 -> int64 -> int64 = rtCallRaw3
let rset : int64 -> (int64 -> int64) -> unit = rtRootSet
let rget : int64 -> (int64 -> int64) = rtRootGet
let cadd : string -> int64 -> int64 = rtCleanerAdd
let gcc : unit -> int64 = rtGcCollect
let hwin : int64 -> int64 -> int64 -> int64 -> int64 -> int64 -> int64 = rtHeapWindowInit
let copyg : (unit -> unit) -> int64 -> int64 -> int64 -> int64 = rtCopyGraph
let hslots : (unit -> unit) -> int64 = heapEntrySlots
printfn "PROBE OK"
EOF
if ! out=$(B_SLOT_AUTO_REMOTE=0 "$B" slot --tag rbt-prelude -- \
    dotnet fsi --quiet --nologo "$W/probe.fsx" 2>&1) || ! grep -Fxq 'PROBE OK' <<< "$out"; then
    printf 'FAIL: dotnet fsi type check of rbt_prelude.fs\n%s\n' "$out"
    exit 1
fi

cat > "$W/probe.fs" <<'EOF'
module RbtPreludeProbe

[<Struct; RawOverlay>]
type ProbeOverlay = { mutable A: int; [<Bits 4>] mutable B: int }

let main (x: int64) : int64 =
    ptrWrite32 x (ptrRead32 x + 1)
    ptrWrite64 (x + 8L) (ptrRead64 (x + 8L) ||| cpuRdtsc ())
    cpuPause ()
    let mutable overlay = structAt<ProbeOverlay> x
    overlay.B <- ptrRead8 x &&& 15
    int64 (overlay.A + overlay.B + overlaySizeOf<ProbeOverlay> ())
EOF
printf '%s\n' os/rc_attrs.fs os/units.fs os/raw.fs os/addr.fs "${W#"$R"/}/probe.fs" > "$W/files.txt"
efi=$(B_ROOT="$R" B_EFI_COMPILER=rbt "$B" path efi --files-from "$W/files.txt")
[[ -s $efi ]] || { echo "FAIL: no native prelude probe image"; exit 1; }
echo "PASS: rbt_prelude int32 signatures and pinned RBTC machine/overlay probe"
