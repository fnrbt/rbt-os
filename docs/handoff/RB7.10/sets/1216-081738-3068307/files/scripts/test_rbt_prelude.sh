#!/usr/bin/env bash
# Claimed test (track RB7): os/rbt_prelude.fs, the intrinsic prelude for rbt-compiler builds
# of the OS (not in os/files.txt; fsc never compiles it).
#  1. Same stubs as fsc's userPrelude (compiler/Main.fs): every CompilerIntrinsic name there,
#     minus win32_*, is declared here, and nothing else except stubs whose attribute line
#     carries the `// rbt-only` marker (builtins only rbt has).
#  2. It type-checks as F# (dotnet fsi) and its stubs have the int32-port signatures (a probe
#     binds each rule's representative stubs to explicitly typed values).
#  3. If $RBTC_LAYER names an rbtc new enough for this prelude (rbt fsc-os 4af7dac5+: units,
#     UTF-8 string stubs, overlay_size_of; the pinned $RBTC that b exports is older until
#     RC bumps tools/build/rbt.pin), rbtc compiles the prelude plus a probe that calls
#     machine intrinsics (with --define ADDR64). Otherwise this part prints SKIP.
set -u
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
P=$R/os/rbt_prelude.fs
W=$(mktemp -d -p "${TMPDIR:-$R/.cache}" rbtprelude.XXXXXX) || exit 2
trap 'rm -rf "$W"' EXIT
fail=0

# 1. Name parity with fsc's prelude.
awk '/^let private userPrelude = """/{f=1;next} f&&/^"""/{exit} f' "$R/compiler/Main.fs" \
  | grep -oE 'CompilerIntrinsic\("[a-z0-9_]+"\)' | grep -v '"win32_' | sort -u > "$W/fsc.names"
grep -v 'rbt-only' "$P" | grep -oE 'CompilerIntrinsic\("[a-z0-9_]+"\)' | sort -u > "$W/rbt.names"
rbtonly=$(grep -c 'CompilerIntrinsic(.*// rbt-only' "$P")
if [ ! -s "$W/fsc.names" ]; then echo "FAIL: no intrinsics found in compiler/Main.fs userPrelude"; exit 1; fi
if ! diff "$W/fsc.names" "$W/rbt.names" > "$W/names.diff"; then
  echo "FAIL: intrinsic names differ from fsc's userPrelude (< fsc only, > rbt only):"; cat "$W/names.diff"; fail=1
else
  echo "PASS: $(wc -l < "$W/fsc.names") intrinsic names match fsc's userPrelude (win32_* excluded; $rbtonly rbt-only stubs skipped)"
fi

# 2. Type-check with the int32 signature rules.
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
if out=$(cd "$W" && dotnet fsi --quiet --nologo "$W/probe.fsx" 2>&1) && echo "$out" | grep -q "PROBE OK"; then
  echo "PASS: rbt_prelude.fs type-checks with the int32 signatures (dotnet fsi)"
else
  echo "$out" | head -20; echo "FAIL: dotnet fsi type check of rbt_prelude.fs"; fail=1
fi

# 3. rbtc (optional until the gate pins an rbtc build).
if [ -n "${RBTC_LAYER:-}" ]; then
  case "$RBTC_LAYER" in *.dll) RB=(dotnet "$RBTC_LAYER") ;; *) RB=("$RBTC_LAYER") ;; esac
  cat > "$W/probe.fs" <<'EOF'
module RbtPreludeProbe
let main (x: int) : int =
    let a = 0x1000L
    if x > 100 then
        ptrWrite32 a (ptrRead32 a + 1)
        ptrWrite64 (a + 8L) (ptrRead64 (a + 8L) ||| cpuRdtsc ())
        cpuPause ()
    x + ptrRead8 a * 0
EOF
  if "${RB[@]}" -o "$W/probe.rbo" --define ADDR64 "$P" "$W/probe.fs" > "$W/rbtc.out" 2>&1; then
    echo "PASS: rbtc compiles rbt_prelude.fs + a machine-intrinsics probe"
  else
    tail -15 "$W/rbtc.out"; echo "FAIL: rbtc"; fail=1
  fi
else
  echo "SKIP: rbtc part (set RBTC_LAYER=path/to/rbtc, rbt fsc-os 4af7dac5+)"
fi

if [ $fail -ne 0 ]; then echo "FAIL: test_rbt_prelude"; exit 1; fi
echo "PASS: test_rbt_prelude"
