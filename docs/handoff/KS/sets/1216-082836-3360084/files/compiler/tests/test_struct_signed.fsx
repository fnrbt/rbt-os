// [<Struct>] overlay fields: int, int16 and sbyte fields sign-extend on read
// (ptr_read8/16/32 zero-extend), with or without units; byte, uint16 and
// uint32 fields and bitfields stay zero-extended. (E: CompReply.Rc -4 read
// back as 4294967292.)
[<Measure>] type sid
[<Struct>]
type T = { mutable Hdr: int64; mutable Rc: int; mutable S16: int16; mutable S8: sbyte
           mutable U8: byte; mutable U16: uint16; mutable U32: uint32; mutable Sid: int<sid>
           [<Bits 4>] mutable B4: int }
[<Struct>]
type W32 = { [<Bits 32>] mutable SW: int; [<Bits 32>] mutable UW: uint32 }
let mutable fails = 0
let check (name: string) (got: int64) (want: int64) =
    if got <> want then
        printfn "FAIL %s: got %d want %d" name got want
        fails <- fails + 1
let buf = Array.zeroCreate<int64> 8
let mutable t = structAt<T> (objAddr buf + 16)
t.Rc <- -4
t.S16 <- -2s
t.S8 <- -3y
t.U8 <- 0xFEuy
t.U16 <- 0xFFFEus
t.U32 <- 0xFFFFFFFEu
t.Sid <- -7<sid>
t.B4 <- 15
check "int" (int64 t.Rc) -4L
check "int<0" (if t.Rc < 0 then 1L else 0L) 1L
check "int16" (int64 t.S16) -2L
check "sbyte" (int64 t.S8) -3L
check "byte" (int64 t.U8) 254L
check "uint16" (int64 t.U16) 65534L
check "uint32" (int64 t.U32) 4294967294L
check "int<sid>" (int64 (int t.Sid)) -7L
check "bits" (int64 t.B4) 15L
// layout: a unit-of-measure int field is 4 bytes (Sid at 24, B4's container at 28)
check "layout Sid+B4 word" (ptrRead64 (objAddr buf + 16 + 24)) 0x0000000FFFFFFFF9L
check "overlaySizeOf T" (int64 (overlaySizeOf<T> ())) 32L
t.Rc <- 0x7FFFFFFF
check "int max" (int64 t.Rc) 2147483647L
t.Rc <- -2147483648
check "int min" (int64 t.Rc) -2147483648L
for v in [-1; -2; 0x7FFFFFFF] do
    t.Rc <- v
    check (sprintf "int %d" v) (int64 t.Rc) (int64 v)
for v in [-1s; -2s; 0x7FFFs] do
    t.S16 <- v
    check (sprintf "int16 %d" v) (int64 t.S16) (int64 v)
for v in [-1y; -2y; 0x7Fy] do
    t.S8 <- v
    check (sprintf "sbyte %d" v) (int64 t.S8) (int64 v)
t.U32 <- 0xFFFFFFFFu
t.U8 <- 0xFFuy
check "uint32 stays positive" (int64 t.U32) 4294967295L
check "byte stays positive" (int64 t.U8) 255L
check "raw ptrRead32 zero-extends" (int64 (ptrRead32 (objAddr buf + 16 + 8))) 2147483647L
let mutable w = structAt<W32> (objAddr buf + 16 + 40)
w.SW <- -5
w.UW <- 0xFFFFFFFBu
check "Bits 32 signed" (int64 w.SW) -5L
check "Bits 32 unsigned" (int64 w.UW) 0xFFFFFFFBL
if fails = 0 then printfn "struct signed ok" else failwithf "%d struct field check(s) failed" fails
