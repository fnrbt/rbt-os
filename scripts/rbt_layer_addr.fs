module RbtLayerAddr

open RbtLayerTest

[<Struct; RawOverlay>]
type AddrTestDesc = { mutable Addr: int64; mutable Len: int; mutable Flags: int16; mutable Status: byte }

[<Struct; RawOverlay>]
type Packed = { [<Bits 4>] mutable Lo: int; [<Bits 4>] mutable Hi: int; mutable Full: int }

// Adjacent 32-bit cursors must not clobber one another or the payload.
let ringRoundTrip (ring: KPtr) =
    kZero ring 48<bytes>
    kWr32 ring 8<bytes> 8
    let mutable errors = 0
    for i = 1 to 25 do
        let head = kRd32 ring 0<bytes>
        let mask = kRd32 ring 8<bytes> - 1
        kWr32 ring (16<bytes> + head * 4<bytes>) (i * 257)
        kWr32 ring 0<bytes> ((head + 1) &&& mask)
        let tail = kRd32 ring 4<bytes>
        if tail = kRd32 ring 0<bytes> || kRd32 ring (16<bytes> + tail * 4<bytes>) <> i * 257 then
            errors <- errors + 1
        kWr32 ring 4<bytes> ((tail + 1) &&& mask)
    errors * 100 + kRd32 ring 0<bytes> * 10 + kRd32 ring 4<bytes>

let check () =
    let k0 = layerScratch 240<bytes>
    kWr64 k0 0<bytes> 0x1_2340_0000L
    kWr32 k0 8<bytes> 1500
    kWr16 k0 12<bytes> 0x8001
    kWr8 k0 14<bytes> 3
    testInt "A" (if kvaOfPaddr (paddrOfKva k0) = k0 then 1 else 0)
    testInt "B" (int ((kRd64 k0 0<bytes>) >>> 20))
    testInt "C" (kRd32 k0 8<bytes>)
    testInt "D" (kRd16 k0 12<bytes>)
    testInt "E" (mmioRd8 (mmioOf (int64 k0)) 14)
    let mutable addrTestD = kStruct<AddrTestDesc> k0
    testInt "F" (int (addrTestD.Addr >>> 20))
    testInt "G" addrTestD.Len
    addrTestD.Len <- 1600
    testInt "H" (kRd32 k0 8<bytes>)
    testInt "I" (bufRaw (bufH 0x1005))
    testInt "J" (int (kDiff (kAdd k0 40<bytes>) k0))
    kWrPtr k0 16<bytes> (kAddL k0 24L<bytes>)
    testInt "K" (int (kDiff (kRdPtr k0 16<bytes>) k0))
    testInt "L" (int (dmaRaw (dmaOfKva k0) - int64 k0))
    kWr64 k0 32<bytes> 5L
    let addrTestOld = kXchg64 k0 32<bytes> 9L
    testInt "M" (int (addrTestOld * 10L + kRd64 k0 32<bytes>))
    testInt "N" (dmaLo32 (dmaOfKva (kptrOf 0x1_2345_6789L)))
    testInt "O" (dmaHi32 (dmaOfKva (kptrOf 0x1_2345_6789L)))
    kWr64 k0 40<bytes> 0x0102030405060708L
    kWr8 k0 48<bytes> 0x55
    kWr8 k0 65<bytes> 7
    kWr32 k0 200<bytes> -1
    kCopy (kAdd k0 56<bytes>) (kAdd k0 40<bytes>) 9<bytes>
    testInt "P" (kRd8 k0 64<bytes> * 1000 + int (kRd64 k0 56<bytes> >>> 56))
    kZero (kAdd k0 56<bytes>) 9<bytes>
    testInt "Q" (int (kRd64 k0 56<bytes>) + kRd8 k0 64<bytes>)
    testInt "R" (kRd8 k0 65<bytes>)
    let addrTestObj = (1, 2)
    testInt "S" (int (int64 (kRaw (kAdd (kptrOfObj addrTestObj) 8<bytes>)) - Raw.objAddr addrTestObj))
    testInt64 "T" (kRaw (kAdd k0 8<bytes>) - kRaw k0)
    testInt "U" (int (pagesToBytes 3<pages>) + int (bytesToPagesCeil 4097L<bytes>))
    testInt "V" (sx32 4294967295L + sx32 2147483648L + lsr32 (-1) 28)
    testInt "W" (if isOnes32 (kRd32 k0 200<bytes>) then 1 else 0)
    testInt "X" (seqDiff (seqAdd 2147483647 3) 2147483647 + (if seqLt 2147483647 (seqAdd 2147483647 1) then 100 else 0))
    testInt "Y" (ip4Octet (ip4Of 192 168 1 77) 0 * 1000 + ip4Octet (ip4Of 192 168 1 77) 3)
    testInt "Z" (int (msToUs 3L<ms>) + int (sectorsToBytes 2L<sectors>) + int (blkToBytes 2L<blk> 4096<bytes/blk>))
    kZero k0 16<bytes>
    let mutable packed = kStruct<Packed> k0
    packed.Lo <- 10
    packed.Hi <- 5
    packed.Full <- 42
    testInt "bits" (if packed.Lo = 10 && packed.Hi = 5 && packed.Full = 42 then kRd8 k0 0<bytes> else -1)
    testInt "ring" (ringRoundTrip k0)

let main () = runLayerTest check
