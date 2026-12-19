/// mem.fs: the layer's hot loops, checked against .NET on the simulated machine.
module MemTests
open System.Text
open HostLayer
open Check

let private block (n: int) = kvaOfPaddr (HostMem.allocPhys (int64 n) * 1L<paddr>)
let private put (k: KPtr) (bytes: byte[]) = bytes |> Array.iteri (fun i b -> kWr8 k (i * 1<bytes>) (int b))
let private get (k: KPtr) (n: int) = Array.init n (fun i -> byte (kRd8 k (i * 1<bytes>)))

let run () =
    group "copy, zero, fill, rows, compare" (fun () ->
        let k = block 4096
        put k [| 1uy .. 16uy |]
        kCopy (kAdd k 4<bytes>) k 8<bytes>
        eq "kCopy forward overlap (dst > src)" [| 1uy; 2uy; 3uy; 4uy; 1uy; 2uy; 3uy; 4uy; 5uy; 6uy; 7uy; 8uy; 13uy; 14uy; 15uy; 16uy |] (get k 16)
        put k [| 1uy .. 16uy |]
        kCopy k (kAdd k 4<bytes>) 8<bytes>
        eq "kCopy backward overlap (dst < src)" [| 5uy; 6uy; 7uy; 8uy; 9uy; 10uy; 11uy; 12uy; 9uy; 10uy; 11uy; 12uy; 13uy; 14uy; 15uy; 16uy |] (get k 16)
        kZero (kAdd k 2<bytes>) 4<bytes>
        eq "kZero" [| 5uy; 6uy; 0uy; 0uy; 0uy; 0uy; 11uy |] (get k 7)
        put k [| 1uy .. 16uy |]
        kCopyL (kAdd k 2<bytes>) k 6L<bytes>
        eq "kCopyL forward overlap" [| 1uy; 2uy; 1uy; 2uy; 3uy; 4uy; 5uy; 6uy; 9uy |] (get k 9)
        kZeroL k 3L<bytes>
        eq "kZeroL" [| 0uy; 0uy; 0uy; 2uy |] (get k 4)
        kFill32 (kAdd k 32<bytes>) 3 0x01020304
        eq "kFill32" [| 4uy; 3uy; 2uy; 1uy; 4uy; 3uy; 2uy; 1uy; 4uy; 3uy; 2uy; 1uy; 0uy |] (get (kAdd k 32<bytes>) 13)
        check "kEq equal" (kEq (kAdd k 32<bytes>) (kAdd k 36<bytes>) 8<bytes>) ""
        check "kEq differs" (not (kEq k (kAdd k 32<bytes>) 4<bytes>)) ""
        // 3 rows of 8 bytes from a 16-byte stride into a 32-byte stride
        let src = block 4096
        let dst = block 4096
        put src [| for i in 0 .. 47 -> byte i |]
        kCopyRows dst 32<bytes> src 16<bytes> 8<bytes> 3
        eq "kCopyRows row 0" [| 0uy .. 7uy |] (get dst 8)
        eq "kCopyRows row 2" [| 32uy .. 39uy |] (get (kAdd dst 64<bytes>) 8)
        eq "kCopyRows leaves the gap" 0 (kRd8 dst 8<bytes>)
        kWr64 src 0<bytes> 3L
        kWr64 src 8<bytes> -1L
        eq "kSum64" 2L (kSum64 src 16<bytes>))

    group "byte order" (fun () ->
        let k = block 4096
        setBe16 k 0<bytes> 0x1234
        setBe32 k 2<bytes> 0x89ABCDEF
        setBe64 k 6<bytes> 0x0102030405060708L
        eq "BE bytes" [| 0x12uy; 0x34uy; 0x89uy; 0xABuy; 0xCDuy; 0xEFuy; 1uy; 2uy; 3uy; 4uy; 5uy; 6uy; 7uy; 8uy |] (get k 14)
        eq "be16" 0x1234 (be16 k 0<bytes>)
        eq "be32 (sx32 form)" (int 0x89ABCDEFu) (be32 k 2<bytes>)
        eq "be64" 0x0102030405060708L (be64 k 6<bytes>))

    group "checksums" (fun () ->
        let k = block 4096
        put k (Encoding.ASCII.GetBytes "123456789")
        eq "crc32 check value" (int 0xCBF43926u) (crc32 k 9<bytes>)
        eq "crc32c check value" (int 0xE3069283u) (crc32c k 9<bytes>)
        let inc = crc32Finish (crc32Update (crc32Update crc32Init k 4<bytes>) (kAdd k 4<bytes>) 5<bytes>)
        eq "crc32 incremental = whole" (crc32 k 9<bytes>) inc
        // RFC 1071 example: 00 01 f2 03 f4 f5 f6 f7 -> one's-complement sum 0xddf2
        put k [| 0x00uy; 0x01uy; 0xf2uy; 0x03uy; 0xf4uy; 0xf5uy; 0xf6uy; 0xf7uy |]
        eq "inetSum (RFC 1071)" 0xddf2 (inetSum k 8<bytes> 0)
        eq "inetSum odd length pads with zero" (inetSum k 8<bytes> 0) (inetSum k 7<bytes> 0xf7))

    group "static blocks" (fun () ->
        let a = kStaticBlock "test.a" 64<bytes>
        let b = kStaticBlock "test.b" 64<bytes>
        check "distinct names, distinct blocks" (a <> b) ""
        eq "same name, same block" a (kStaticBlock "test.a" 64<bytes>)
        eq "zeroed" 0L (kRd64 a 56<bytes>))
