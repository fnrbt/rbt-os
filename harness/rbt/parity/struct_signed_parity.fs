module StructSignedParity

// Words 0–7 contain the raw layout; words 8 onward contain actual readbacks.
type RawOverlayAttribute() =
    inherit System.Attribute()

[<Measure>] type sid

[<Struct; RawOverlay>]
type T = { mutable Hdr: int64; mutable Rc: int; mutable S16: int16; mutable S8: sbyte
           mutable U8: byte; mutable U16: uint16; mutable U32: uint32; mutable Sid: int<sid>
           [<Bits 4>] mutable B4: int }

[<Struct; RawOverlay>]
type W32 = { [<Bits 32>] mutable SW: int; [<Bits 32>] mutable UW: uint32 }

let write (addr: int64) (slot: int) (value: int64) =
    ptrWrite64 (addr + int64 slot * 8L) value

let main (addr: int64) : int =
    let mutable t = structAt<T> addr
    t.Rc <- -4
    t.S16 <- -2s
    t.S8 <- -3y
    t.U8 <- 0xFEuy
    t.U16 <- 0xFFFEus
    t.U32 <- 0xFFFFFFFEu
    t.Sid <- -7<sid>
    t.B4 <- 15
    write addr 8 (int64 t.Rc)
    write addr 9 (if t.Rc < 0 then 1L else 0L)
    write addr 10 (int64 t.S16)
    write addr 11 (int64 t.S8)
    write addr 12 (int64 t.U8)
    write addr 13 (int64 t.U16)
    write addr 14 (int64 t.U32)
    write addr 15 (int64 (int t.Sid))
    write addr 16 (int64 t.B4)
    t.Rc <- 0x7FFFFFFF
    write addr 17 (int64 t.Rc)
    t.Rc <- -2147483648
    write addr 18 (int64 t.Rc)
    t.Rc <- -1
    write addr 19 (int64 t.Rc)
    t.Rc <- -2
    write addr 20 (int64 t.Rc)
    t.S16 <- -1s
    write addr 21 (int64 t.S16)
    t.S16 <- -2s
    write addr 31 (int64 t.S16)
    t.S16 <- 0x7FFFs
    write addr 22 (int64 t.S16)
    t.S8 <- -1y
    write addr 23 (int64 t.S8)
    t.S8 <- -2y
    write addr 32 (int64 t.S8)
    t.S8 <- 0x7Fy
    write addr 24 (int64 t.S8)
    t.U32 <- 0xFFFFFFFFu
    t.U8 <- 0xFFuy
    write addr 25 (int64 t.U32)
    write addr 26 (int64 t.U8)
    t.Rc <- 0x7FFFFFFF
    write addr 33 (int64 t.Rc)
    write addr 34 (int64 (ptrRead32 (addr + 8L)))
    t.Rc <- -1
    write addr 27 (int64 (ptrRead32 (addr + 8L)) &&& 0xFFFFFFFFL)
    let mutable w = structAt<W32> (addr + 32L)
    w.SW <- -5
    w.UW <- 0xFFFFFFFBu
    write addr 28 (int64 w.SW)
    write addr 29 (int64 w.UW)
    write addr 30 (int64 (overlaySizeOf<T> ()))
    0
