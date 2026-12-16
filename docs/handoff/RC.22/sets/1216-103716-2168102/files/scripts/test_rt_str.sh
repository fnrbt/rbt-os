#!/usr/bin/env bash
# Claimed test (tracks RB7/RB8): os/rt_str.fs, the layer's string text API, gives
# the same UTF-8 bytes under both compilers.
#  1. fsc JIT (the fsc header branch): lengths, every byte of ASCII and non-ASCII
#     strings, strCopyBytes truncation at a code-point boundary.
#  2. dotnet fsi --define:RBT --define:ADDR64 with a host prelude whose rbt-only
#     string stubs are .NET's UTF-8 encoder/decoder: the RBT branch must match
#     Encoding.UTF8 byte for byte (surrogate pairs, a lone surrogate -> U+FFFD),
#     and strFromBytes must round-trip.
set -u
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
W=$(mktemp -d -p "${TMPDIR:-$R/.cache}" rtstr.XXXXXX) || exit 2
trap 'rm -rf "$W"' EXIT
fail=0

# 1. fsc
FSC=${FSC:-$("$R/tools/build/b" path fsc | tail -1)}
{ sed '1,2d' "$R/os/units.fs"
  echo "module Raw ="; sed '1d' "$R/os/raw.fs" | sed 's/^/    /'
  sed '1,2d' "$R/os/addr.fs"; sed '1,2d' "$R/os/rt_str.fs"; cat <<'EOF'
let rtStrBuf = (0,0,0,0,0,0,0,0)
let rtStrDst = kAdd (kptrOfObj rtStrBuf) 8<bytes>
let rtStrT () =
    printfn "A %d" (int (strByteLen "hello"))
    printfn "B %d" (int (strByteLen "héllo €"))
    printfn "C %d" (strByteAt "héllo" 1 * 1000 + strByteAt "héllo" 2)
    printfn "D %d" (strByteAt "abc" 3 + strByteAt "abc" (-1))
    // "a€" = 61 E2 82 AC: a 3-byte cap must stop before the euro sign.
    printfn "E %d" (int (strCopyBytes "a€" rtStrDst 3<bytes>))
    printfn "F %d" (int (strCopyBytes "a€" rtStrDst 4<bytes>) * 1000 + kRd8 rtStrDst 3<bytes>)
rtStrT ()
EOF
} > "$W/t.fsx"
(cd "$W" && TMPDIR="$W" timeout 600 "$FSC" "$W/t.fsx") > "$W/fsc.out" 2>&1
got=$(grep -aE '^[A-F] -?[0-9]+$' "$W/fsc.out" | tr '\n' ' ')
want="A 5 B 10 C 195169 D 0 E 1 F 4172 "
if [ "$got" = "$want" ]; then echo "PASS: rt_str fsc branch"
else echo "got:  $got"; echo "want: $want"; tail -15 "$W/fsc.out"; echo "FAIL: rt_str fsc branch"; fail=1; fi

# 2. RBT branch on .NET
cat > "$W/host.fs" <<'EOF'
[<AutoOpen>]
module HostPrelude
// Loaded after os/rbt_prelude.fs: shadows its memory and string stubs with host versions.
open System.Runtime.InteropServices
let ptrRead8 (a: int64) : int = int (Marshal.ReadByte(nativeint a))
let ptrRead16 (a: int64) : int = int (uint16 (Marshal.ReadInt16(nativeint a)))
let ptrRead32 (a: int64) : int = Marshal.ReadInt32(nativeint a)
let ptrRead64 (a: int64) : int64 = Marshal.ReadInt64(nativeint a)
let ptrWrite8 (a: int64) (v: int) : unit = Marshal.WriteByte(nativeint a, byte v)
let ptrWrite16 (a: int64) (v: int) : unit = Marshal.WriteInt16(nativeint a, int16 v)
let ptrWrite32 (a: int64) (v: int) : unit = Marshal.WriteInt32(nativeint a, v)
let ptrWrite64 (a: int64) (v: int64) : unit = Marshal.WriteInt64(nativeint a, v)
let cpuXchg64 (a: int64) (v: int64) : int64 = let o = ptrRead64 a in ptrWrite64 a v; o
let structAt<'T> (a: int64) : 'T = Unchecked.defaultof<'T>
let objAddr (_x: 'a) : int64 = 0L
let utf8 = System.Text.UTF8Encoding(false, false)
let strUtf8Length (s: string) : int64 = int64 (utf8.GetByteCount s)
let strUtf8Encode (s: string) (dst: int64) (cap: int64) : int64 =
    // whole code points that fit in cap
    let mutable n = 0
    let mutable k = 0
    while k < s.Length do
        let u = if System.Char.IsHighSurrogate s.[k] && k + 1 < s.Length && System.Char.IsLowSurrogate s.[k + 1] then 2 else 1
        let b = utf8.GetBytes(s.Substring(k, u))
        if int64 (n + b.Length) <= cap then
            if dst <> 0L then Marshal.Copy(b, 0, nativeint (dst + int64 n), b.Length)
            n <- n + b.Length
            k <- k + u
        else k <- s.Length
    int64 n
let strFromUtf8 (src: int64) (len: int64) : string =
    let b = Array.zeroCreate<byte> (int len)
    Marshal.Copy(nativeint src, b, 0, int len)
    utf8.GetString b
EOF
cat > "$W/run.fs" <<'EOF'
module RtStrRun
open System.Runtime.InteropServices
let check (s: string) =
    let want = utf8.GetBytes s
    let mutable ok = int (strByteLen s) = want.Length
    for i in 0 .. want.Length - 1 do
        if strByteAt s i <> int want.[i] then ok <- false
    if strByteAt s want.Length <> 0 then ok <- false
    let buf = Marshal.AllocHGlobal 64
    let k = kptrOf (int64 buf)
    let n = strCopyBytes s k 64<bytes>
    if int n <> want.Length then ok <- false
    if strFromBytes k n <> utf8.GetString want then ok <- false
    // a cap that splits the last code point stops at its start
    if want.Length > 1 then
        let m = int (strCopyBytes s k ((want.Length - 1) * 1<bytes>))
        if m > want.Length - 1 || (m < want.Length && (int want.[m] &&& 0xC0) = 0x80) then ok <- false
    Marshal.FreeHGlobal buf
    ok
let cases = [ ""; "hello"; "héllo €"; "\U0001D11Ex"; "a\uD800b"; "\uDC00"; "中文 ok" ]
let bad = cases |> List.filter (fun s -> not (check s))
printfn "RBT %d" (List.length cases - List.length bad)
for s in bad do printfn "mismatch: %A" s
EOF
cat > "$W/run.fsx" <<EOF
#load "$R/os/rbt_prelude.fs" "$W/host.fs" "$R/os/units.fs" "$R/os/raw.fs" "$R/os/addr.fs" "$R/os/rt_str.fs" "$W/run.fs"
EOF
(cd "$W" && timeout 600 dotnet fsi --quiet --nologo --define:RBT --define:ADDR64 "$W/run.fsx") > "$W/fsi.out" 2>&1
if grep -qx 'RBT 7' "$W/fsi.out"; then echo "PASS: rt_str RBT branch matches UTF-8 byte for byte (7 strings)"
else tail -20 "$W/fsi.out"; echo "FAIL: rt_str RBT branch"; fail=1; fi

if [ $fail -ne 0 ]; then echo "FAIL: test_rt_str"; exit 1; fi
echo "PASS: test_rt_str"
