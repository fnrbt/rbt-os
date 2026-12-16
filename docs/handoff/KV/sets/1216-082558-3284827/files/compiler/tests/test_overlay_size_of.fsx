// overlaySizeOf<'T> (): byte span of a [<Struct>] layout record, a
// compile-time constant (max field offset + width, no tail padding; agreed
// with RC/RB7 as the rbt RawOverlay.layoutSize rule).
[<Struct>]
type AB = { A: int; B: int64 }                 // B aligned to 8 -> 16
[<Struct>]
type Bits3 = { [<Bits 3>] X: int; [<Bits 5>] Y: int; Z: byte }   // container 0..3, Z at 4 -> 5
[<Struct>]
type Tail = { L: int64; S: byte }              // no tail padding -> 9
[<Struct>]
type Wide = { [<Bits 30>] P: int; [<Bits 4>] Q: int }            // second container 4..7 -> 8
[<Struct>]
type Mixed = { M8: byte; M16: int16; mutable M32: int; M64: int64 }       // 0,2,4,8 -> 16
type AliasAB = AB
let mutable fails = 0
let check (name: string) (got: int) (want: int) =
    if got <> want then
        printfn "FAIL %s: got %d want %d" name got want
        fails <- fails + 1
check "AB" (overlaySizeOf<AB> ()) 16
check "Bits3" (overlaySizeOf<Bits3> ()) 5
check "Tail" (overlaySizeOf<Tail> ()) 9
check "Wide" (overlaySizeOf<Wide> ()) 8
check "Mixed" (overlaySizeOf<Mixed> ()) 16
check "alias" (overlaySizeOf<AliasAB> ()) 16
// a stride computed from it
let buf = Array.zeroCreate<int64> 8
let base0 = objAddr buf + 16
let stride = overlaySizeOf<Mixed> ()
let mutable r1 = structAt<Mixed> (base0 + stride)
r1.M32 <- 0x5A5A
check "stride" (ptrRead32 (base0 + stride + 4)) 0x5A5A
if fails = 0 then printfn "overlaySizeOf ok" else failwithf "%d overlaySizeOf check(s) failed" fails
