module StructSignedParity
// Overlay field sign rules, run unchanged under fsc and rbt (scripts/test_struct_sign_parity.sh).
// Same cases as compiler/tests/test_struct_signed.fsx (K, KS), written as a scalar program: no
// printfn, lists or arrays, so rbt runs it natively without the F# runtime. int, int16 and sbyte
// fields (and int<sid>) sign-extend on read; byte, uint16, uint32 and [<Bits>] fields stay
// zero-extended. Raw ptrRead32 returns the int of the prelude (64-bit under fsc's default prelude,
// int32 under rbt), so its check masks to the 32 bits. main writes each readback to word 8+i of the
// buffer at addr and returns the number of failed checks.

type RawOverlayAttribute() =
    inherit System.Attribute()

[<Measure>] type sid

#if ADDR64
let pw (x: int64) = x
#else
let pw (x: int64) = int x
#endif

[<Struct; RawOverlay>]
type T = { mutable Hdr: int64; mutable Rc: int; mutable S16: int16; mutable S8: sbyte
           mutable U8: byte; mutable U16: uint16; mutable U32: uint32; mutable Sid: int<sid>
           [<Bits 4>] mutable B4: int }

// A full-width bitfield: signed types sign-extend (as a plain int would), uint32 stays positive.
[<Struct; RawOverlay>]
type U = { [<Bits 32>] mutable SW: int; [<Bits 32>] mutable UW: uint32 }

let mutable fails = 0
let mutable slot = 0
let mutable outBase = 0L

let check (got: int64) (want: int64) =
    ptrWrite64 (pw (outBase + 64L + int64 slot * 8L)) (pw got)
    slot <- slot + 1
    if got <> want then fails <- fails + 1

let main (addr: int64) : int =
    outBase <- addr
    let mutable t = structAt<T> (pw addr)
    t.Rc <- -4
    t.S16 <- -2s
    t.S8 <- -3y
    t.U8 <- 0xFEuy
    t.U16 <- 0xFFFEus
    t.U32 <- 0xFFFFFFFEu
    t.Sid <- -7<sid>
    t.B4 <- 15
    check (int64 t.Rc) -4L
    check (if t.Rc < 0 then 1L else 0L) 1L
    check (int64 t.S16) -2L
    check (int64 t.S8) -3L
    check (int64 t.U8) 254L
    check (int64 t.U16) 65534L
    check (int64 t.U32) 4294967294L
    check (int64 (int t.Sid)) -7L
    check (int64 t.B4) 15L
    t.Rc <- 0x7FFFFFFF
    check (int64 t.Rc) 2147483647L
    t.Rc <- -2147483648
    check (int64 t.Rc) -2147483648L
    t.Rc <- -1
    check (int64 t.Rc) -1L
    t.Rc <- -2
    check (int64 t.Rc) -2L
    t.S16 <- -1s
    check (int64 t.S16) -1L
    t.S16 <- 0x7FFFs
    check (int64 t.S16) 32767L
    t.S8 <- -1y
    check (int64 t.S8) -1L
    t.S8 <- 0x7Fy
    check (int64 t.S8) 127L
    t.U32 <- 0xFFFFFFFFu
    t.U8 <- 0xFFuy
    check (int64 t.U32) 4294967295L
    check (int64 t.U8) 255L
    t.Rc <- -1
    check (int64 (ptrRead32 (pw (addr + 8L))) &&& 0xFFFFFFFFL) 4294967295L   // raw read: the bits, either int width
    let mutable u = structAt<U> (pw (addr + 32L))
    u.SW <- -5
    u.UW <- 0xFFFFFFFBu
    check (int64 u.SW) -5L
    check (int64 u.UW) 4294967291L
    fails
