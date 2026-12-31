module VmAppleAes

// ============================================================================
// Phase 2.3: Pure-F# vmapple-aes Paravirt AES-256-CBC & AES-256-XTS MMIO + DMA
// Engine (required by macOS APFS & Keybag).
//
// Features:
//   - Pure-F# FIPS 197 AES-256 block cipher (key expansion, encrypt, decrypt).
//   - AES-256-CBC (NIST SP 800-38A) with IV chaining and chaining state output.
//   - AES-256-XTS (IEEE P1619-2007) with GF(2^128) tweak multiplication AND
//     full ciphertext stealing (CTS) for non-block-aligned sectors.
//   - Paravirt MMIO register bank + chained command-descriptor FIFO doorbell
//     operating strictly through an explicit attenuated GuestDma capability.
//   - Explicit virtual hardware keyslots (UID / GID0 / GID1) seeded via init.
//
// Obeys os/ARCHITECTURE.md strictly:
//   - Idiomatic F# DUs & records, ZERO [<NoAlloc>], ZERO mutable globals.
//   - Zero ambient authority: DMA and IRQ callbacks are passed explicitly.
// ============================================================================

open VmAppleAdt

// ---- Pure-F# FIPS 197 AES-256 + CBC + IEEE 1619 XTS Core -------------------

module AesCore =

    let private sbox : byte[] =
        [| 0x63uy; 0x7cuy; 0x77uy; 0x7buy; 0xf2uy; 0x6buy; 0x6fuy; 0xc5uy; 0x30uy; 0x01uy; 0x67uy; 0x2buy; 0xfeuy; 0xd7uy; 0xabuy; 0x76uy
           0xcauy; 0x82uy; 0xc9uy; 0x7duy; 0xfauy; 0x59uy; 0x47uy; 0xf0uy; 0xaduy; 0xd4uy; 0xa2uy; 0xafuy; 0x9cuy; 0xa4uy; 0x72uy; 0xc0uy
           0xb7uy; 0xfduy; 0x93uy; 0x26uy; 0x36uy; 0x3fuy; 0xf7uy; 0xccuy; 0x34uy; 0xa5uy; 0xe5uy; 0xf1uy; 0x71uy; 0xd8uy; 0x31uy; 0x15uy
           0x04uy; 0xc7uy; 0x23uy; 0xc3uy; 0x18uy; 0x96uy; 0x05uy; 0x9auy; 0x07uy; 0x12uy; 0x80uy; 0xe2uy; 0xebuy; 0x27uy; 0xb2uy; 0x75uy
           0x09uy; 0x83uy; 0x2cuy; 0x1auy; 0x1buy; 0x6euy; 0x5auy; 0xa0uy; 0x52uy; 0x3buy; 0xd6uy; 0xb3uy; 0x29uy; 0xe3uy; 0x2fuy; 0x84uy
           0x53uy; 0xd1uy; 0x00uy; 0xeduy; 0x20uy; 0xfcuy; 0xb1uy; 0x5buy; 0x6auy; 0xcbuy; 0xbeuy; 0x39uy; 0x4auy; 0x4cuy; 0x58uy; 0xcfuy
           0xd0uy; 0xefuy; 0xaauy; 0xfbuy; 0x43uy; 0x4duy; 0x33uy; 0x85uy; 0x45uy; 0xf9uy; 0x02uy; 0x7fuy; 0x50uy; 0x3cuy; 0x9fuy; 0xa8uy
           0x51uy; 0xa3uy; 0x40uy; 0x8fuy; 0x92uy; 0x9duy; 0x38uy; 0xf5uy; 0xbcuy; 0xb6uy; 0xdauy; 0x21uy; 0x10uy; 0xffuy; 0xf3uy; 0xd2uy
           0xcduy; 0x0cuy; 0x13uy; 0xecuy; 0x5fuy; 0x97uy; 0x44uy; 0x17uy; 0xc4uy; 0xa7uy; 0x7euy; 0x3duy; 0x64uy; 0x5duy; 0x19uy; 0x73uy
           0x60uy; 0x81uy; 0x4fuy; 0xdcuy; 0x22uy; 0x2auy; 0x90uy; 0x88uy; 0x46uy; 0xeeuy; 0xb8uy; 0x14uy; 0xdeuy; 0x5euy; 0x0buy; 0xdbuy
           0xe0uy; 0x32uy; 0x3auy; 0x0auy; 0x49uy; 0x06uy; 0x24uy; 0x5cuy; 0xc2uy; 0xd3uy; 0xacuy; 0x62uy; 0x91uy; 0x95uy; 0xe4uy; 0x79uy
           0xe7uy; 0xc8uy; 0x37uy; 0x6duy; 0x8duy; 0xd5uy; 0x4euy; 0xa9uy; 0x6cuy; 0x56uy; 0xf4uy; 0xeauy; 0x65uy; 0x7auy; 0xaeuy; 0x08uy
           0xbauy; 0x78uy; 0x25uy; 0x2euy; 0x1cuy; 0xa6uy; 0xb4uy; 0xc6uy; 0xe8uy; 0xdduy; 0x74uy; 0x1fuy; 0x4buy; 0xbduy; 0x8buy; 0x8auy
           0x70uy; 0x3euy; 0xb5uy; 0x66uy; 0x48uy; 0x03uy; 0xf6uy; 0x0euy; 0x61uy; 0x35uy; 0x57uy; 0xb9uy; 0x86uy; 0xc1uy; 0x1duy; 0x9euy
           0xe1uy; 0xf8uy; 0x98uy; 0x11uy; 0x69uy; 0xd9uy; 0x8euy; 0x94uy; 0x9buy; 0x1euy; 0x87uy; 0xe9uy; 0xceuy; 0x55uy; 0x28uy; 0xdfuy
           0x8cuy; 0xa1uy; 0x89uy; 0x0duy; 0xbfuy; 0xe6uy; 0x42uy; 0x68uy; 0x41uy; 0x99uy; 0x2duy; 0x0fuy; 0xb0uy; 0x54uy; 0xbbuy; 0x16uy |]

    let private invSbox : byte[] =
        [| 0x52uy; 0x09uy; 0x6auy; 0xd5uy; 0x30uy; 0x36uy; 0xa5uy; 0x38uy; 0xbfuy; 0x40uy; 0xa3uy; 0x9euy; 0x81uy; 0xf3uy; 0xd7uy; 0xfbuy
           0x7cuy; 0xe3uy; 0x39uy; 0x82uy; 0x9buy; 0x2fuy; 0xffuy; 0x87uy; 0x34uy; 0x8euy; 0x43uy; 0x44uy; 0xc4uy; 0xdeuy; 0xe9uy; 0xcbuy
           0x54uy; 0x7buy; 0x94uy; 0x32uy; 0xa6uy; 0xc2uy; 0x23uy; 0x3duy; 0xeeuy; 0x4cuy; 0x95uy; 0x0buy; 0x42uy; 0xfauy; 0xc3uy; 0x4euy
           0x08uy; 0x2euy; 0xa1uy; 0x66uy; 0x28uy; 0xd9uy; 0x24uy; 0xb2uy; 0x76uy; 0x5buy; 0xa2uy; 0x49uy; 0x6duy; 0x8buy; 0xd1uy; 0x25uy
           0x72uy; 0xf8uy; 0xf6uy; 0x64uy; 0x86uy; 0x68uy; 0x98uy; 0x16uy; 0xd4uy; 0xa4uy; 0x5cuy; 0xccuy; 0x5duy; 0x65uy; 0xb6uy; 0x92uy
           0x6cuy; 0x70uy; 0x48uy; 0x50uy; 0xfduy; 0xeduy; 0xb9uy; 0xdauy; 0x5euy; 0x15uy; 0x46uy; 0x57uy; 0xa7uy; 0x8duy; 0x9duy; 0x84uy
           0x90uy; 0xd8uy; 0xabuy; 0x00uy; 0x8cuy; 0xbcuy; 0xd3uy; 0x0auy; 0xf7uy; 0xe4uy; 0x58uy; 0x05uy; 0xb8uy; 0xb3uy; 0x45uy; 0x06uy
           0xd0uy; 0x2cuy; 0x1euy; 0x8fuy; 0xcauy; 0x3fuy; 0x0fuy; 0x02uy; 0xc1uy; 0xafuy; 0xbduy; 0x03uy; 0x01uy; 0x13uy; 0x8auy; 0x6buy
           0x3auy; 0x91uy; 0x11uy; 0x41uy; 0x4fuy; 0x67uy; 0xdcuy; 0xeauy; 0x97uy; 0xf2uy; 0xcfuy; 0xceuy; 0xf0uy; 0xb4uy; 0xe6uy; 0x73uy
           0x96uy; 0xacuy; 0x74uy; 0x22uy; 0xe7uy; 0xaduy; 0x35uy; 0x85uy; 0xe2uy; 0xf9uy; 0x37uy; 0xe8uy; 0x1cuy; 0x75uy; 0xdfuy; 0x6euy
           0x47uy; 0xf1uy; 0x1auy; 0x71uy; 0x1duy; 0x29uy; 0xc5uy; 0x89uy; 0x6fuy; 0xb7uy; 0x62uy; 0x0euy; 0xaauy; 0x18uy; 0xbeuy; 0x1buy
           0xfcuy; 0x56uy; 0x3euy; 0x4buy; 0xc6uy; 0xd2uy; 0x79uy; 0x20uy; 0x9auy; 0xdbuy; 0xc0uy; 0xfeuy; 0x78uy; 0xcduy; 0x5auy; 0xf4uy
           0x1fuy; 0xdduy; 0xa8uy; 0x33uy; 0x88uy; 0x07uy; 0xc7uy; 0x31uy; 0xb1uy; 0x12uy; 0x10uy; 0x59uy; 0x27uy; 0x80uy; 0xecuy; 0x5fuy
           0x60uy; 0x51uy; 0x7fuy; 0xa9uy; 0x19uy; 0xb5uy; 0x4auy; 0x0duy; 0x2duy; 0xe5uy; 0x7auy; 0x9fuy; 0x93uy; 0xc9uy; 0x9cuy; 0xefuy
           0xa0uy; 0xe0uy; 0x3buy; 0x4duy; 0xaeuy; 0x2auy; 0xf5uy; 0xb0uy; 0xc8uy; 0xebuy; 0xbbuy; 0x3cuy; 0x83uy; 0x53uy; 0x99uy; 0x61uy
           0x17uy; 0x2buy; 0x04uy; 0x7euy; 0xbauy; 0x77uy; 0xd6uy; 0x26uy; 0xe1uy; 0x69uy; 0x14uy; 0x63uy; 0x55uy; 0x21uy; 0x0cuy; 0x7duy |]

    let private rcon : byte[] =
        [| 0x00uy; 0x01uy; 0x02uy; 0x04uy; 0x08uy; 0x10uy; 0x20uy; 0x40uy; 0x80uy; 0x1buy; 0x36uy |]

    type KeySchedule256 =
        { RoundKeys: byte[] } // 15 round keys x 16 bytes = 240 bytes

    let private xtime (b: byte) : byte =
        let v = int b
        let shifted = (v <<< 1) &&& 0xFF
        byte (if (v &&& 0x80) <> 0 then shifted ^^^ 0x1B else shifted)

    let private gfMul (a: byte) (b: byte) : byte =
        let mutable p = 0uy
        let mutable aa = a
        let mutable bb = b
        let mutable i = 0
        while i < 8 do
            if (bb &&& 1uy) <> 0uy then p <- p ^^^ aa
            aa <- xtime aa
            bb <- bb >>> 1
            i <- i + 1
        p

    /// Expand a 32-byte (256-bit) AES key into 15 round keys (240 bytes) per FIPS 197.
    let expandKey256 (key: byte[]) (keyOff: int) : KeySchedule256 =
        let rk = Array.zeroCreate<byte> 240
        let mutable i = 0
        while i < 32 do
            rk.[i] <- key.[keyOff + i]
            i <- i + 1
        let mutable bytesGenerated = 32
        let mutable rconIdx = 1
        while bytesGenerated < 240 do
            let mutable t0 = rk.[bytesGenerated - 4]
            let mutable t1 = rk.[bytesGenerated - 3]
            let mutable t2 = rk.[bytesGenerated - 2]
            let mutable t3 = rk.[bytesGenerated - 1]
            if (bytesGenerated &&& 31) = 0 then
                // RotWord + SubWord + Rcon
                let tmp = t0
                t0 <- sbox.[int t1] ^^^ rcon.[rconIdx]
                t1 <- sbox.[int t2]
                t2 <- sbox.[int t3]
                t3 <- sbox.[int tmp]
                rconIdx <- rconIdx + 1
            elif (bytesGenerated &&& 31) = 16 then
                // Extra SubWord for AES-256 (Nk = 8)
                t0 <- sbox.[int t0]
                t1 <- sbox.[int t1]
                t2 <- sbox.[int t2]
                t3 <- sbox.[int t3]
            rk.[bytesGenerated] <- rk.[bytesGenerated - 32] ^^^ t0
            rk.[bytesGenerated + 1] <- rk.[bytesGenerated - 31] ^^^ t1
            rk.[bytesGenerated + 2] <- rk.[bytesGenerated - 30] ^^^ t2
            rk.[bytesGenerated + 3] <- rk.[bytesGenerated - 29] ^^^ t3
            bytesGenerated <- bytesGenerated + 4
        { RoundKeys = rk }

    let private addRoundKey (st: byte[]) (rk: byte[]) (rkOff: int) : unit =
        let mutable i = 0
        while i < 16 do
            st.[i] <- st.[i] ^^^ rk.[rkOff + i]
            i <- i + 1

    let private subBytes (st: byte[]) : unit =
        let mutable i = 0
        while i < 16 do
            st.[i] <- sbox.[int st.[i]]
            i <- i + 1

    let private invSubBytes (st: byte[]) : unit =
        let mutable i = 0
        while i < 16 do
            st.[i] <- invSbox.[int st.[i]]
            i <- i + 1

    let private shiftRows (st: byte[]) : unit =
        let t1 = st.[1]
        st.[1] <- st.[5]; st.[5] <- st.[9]; st.[9] <- st.[13]; st.[13] <- t1
        let t2 = st.[2]
        let t6 = st.[6]
        st.[2] <- st.[10]; st.[6] <- st.[14]; st.[10] <- t2; st.[14] <- t6
        let t15 = st.[15]
        st.[15] <- st.[11]; st.[11] <- st.[7]; st.[7] <- st.[3]; st.[3] <- t15

    let private invShiftRows (st: byte[]) : unit =
        let t13 = st.[13]
        st.[13] <- st.[9]; st.[9] <- st.[5]; st.[5] <- st.[1]; st.[1] <- t13
        let t2 = st.[2]
        let t6 = st.[6]
        st.[2] <- st.[10]; st.[6] <- st.[14]; st.[10] <- t2; st.[14] <- t6
        let t3 = st.[3]
        st.[3] <- st.[7]; st.[7] <- st.[11]; st.[11] <- st.[15]; st.[15] <- t3

    let private mixColumns (st: byte[]) : unit =
        let mutable c = 0
        while c < 4 do
            let b = c * 4
            let s0 = st.[b]
            let s1 = st.[b + 1]
            let s2 = st.[b + 2]
            let s3 = st.[b + 3]
            let t = s0 ^^^ s1 ^^^ s2 ^^^ s3
            st.[b] <- s0 ^^^ t ^^^ xtime (s0 ^^^ s1)
            st.[b + 1] <- s1 ^^^ t ^^^ xtime (s1 ^^^ s2)
            st.[b + 2] <- s2 ^^^ t ^^^ xtime (s2 ^^^ s3)
            st.[b + 3] <- s3 ^^^ t ^^^ xtime (s3 ^^^ s0)
            c <- c + 1

    let private invMixColumns (st: byte[]) : unit =
        let mutable c = 0
        while c < 4 do
            let b = c * 4
            let s0 = st.[b]
            let s1 = st.[b + 1]
            let s2 = st.[b + 2]
            let s3 = st.[b + 3]
            st.[b] <- gfMul 0x0euy s0 ^^^ gfMul 0x0buy s1 ^^^ gfMul 0x0duy s2 ^^^ gfMul 0x09uy s3
            st.[b + 1] <- gfMul 0x09uy s0 ^^^ gfMul 0x0euy s1 ^^^ gfMul 0x0buy s2 ^^^ gfMul 0x0duy s3
            st.[b + 2] <- gfMul 0x0duy s0 ^^^ gfMul 0x09uy s1 ^^^ gfMul 0x0euy s2 ^^^ gfMul 0x0buy s3
            st.[b + 3] <- gfMul 0x0buy s0 ^^^ gfMul 0x0duy s1 ^^^ gfMul 0x09uy s2 ^^^ gfMul 0x0euy s3
            c <- c + 1

    /// Encrypt one 16-byte block with AES-256 (FIPS 197).
    let encryptBlock (ks: KeySchedule256) (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) : unit =
        let st = Array.zeroCreate<byte> 16
        let mutable i = 0
        while i < 16 do
            st.[i] <- src.[srcOff + i]
            i <- i + 1
        addRoundKey st ks.RoundKeys 0
        let mutable round = 1
        while round < 14 do
            subBytes st
            shiftRows st
            mixColumns st
            addRoundKey st ks.RoundKeys (round * 16)
            round <- round + 1
        subBytes st
        shiftRows st
        addRoundKey st ks.RoundKeys (14 * 16)
        i <- 0
        while i < 16 do
            dst.[dstOff + i] <- st.[i]
            i <- i + 1

    /// Decrypt one 16-byte block with AES-256 (FIPS 197).
    let decryptBlock (ks: KeySchedule256) (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) : unit =
        let st = Array.zeroCreate<byte> 16
        let mutable i = 0
        while i < 16 do
            st.[i] <- src.[srcOff + i]
            i <- i + 1
        addRoundKey st ks.RoundKeys (14 * 16)
        let mutable round = 13
        while round >= 1 do
            invShiftRows st
            invSubBytes st
            addRoundKey st ks.RoundKeys (round * 16)
            invMixColumns st
            round <- round - 1
        invShiftRows st
        invSubBytes st
        addRoundKey st ks.RoundKeys 0
        i <- 0
        while i < 16 do
            dst.[dstOff + i] <- st.[i]
            i <- i + 1

    /// AES-256-CBC encrypt (in-place or out-of-place). Updates `iv` to the last ciphertext block.
    let cbcEncrypt (ks: KeySchedule256) (iv: byte[]) (src: byte[]) (dst: byte[]) (len: int) : bool =
        if len < 0 || (len &&& 15) <> 0 || iv.Length < 16 || src.Length < len || dst.Length < len then false
        else
            let blk = Array.zeroCreate<byte> 16
            let mutable off = 0
            while off < len do
                let mutable i = 0
                while i < 16 do
                    blk.[i] <- src.[off + i] ^^^ iv.[i]
                    i <- i + 1
                encryptBlock ks blk 0 dst off
                i <- 0
                while i < 16 do
                    iv.[i] <- dst.[off + i]
                    i <- i + 1
                off <- off + 16
            true

    /// AES-256-CBC decrypt (safe even if src and dst alias!). Updates `iv` to the last ciphertext block.
    let cbcDecrypt (ks: KeySchedule256) (iv: byte[]) (src: byte[]) (dst: byte[]) (len: int) : bool =
        if len < 0 || (len &&& 15) <> 0 || iv.Length < 16 || src.Length < len || dst.Length < len then false
        else
            let ct = Array.zeroCreate<byte> 16
            let dec = Array.zeroCreate<byte> 16
            let mutable off = 0
            while off < len do
                let mutable i = 0
                while i < 16 do
                    ct.[i] <- src.[off + i]
                    i <- i + 1
                decryptBlock ks ct 0 dec 0
                i <- 0
                while i < 16 do
                    dst.[off + i] <- dec.[i] ^^^ iv.[i]
                    iv.[i] <- ct.[i]
                    i <- i + 1
                off <- off + 16
            true

    /// Multiply 16-byte XTS tweak by alpha in GF(2^128) (IEEE P1619 polynomial x^128+x^7+x^2+x+1).
    let xtsMulAlpha (tweak: byte[]) : unit =
        let carry = (tweak.[15] &&& 0x80uy) <> 0uy
        let mutable i = 15
        while i > 0 do
            tweak.[i] <- (tweak.[i] <<< 1) ||| (tweak.[i - 1] >>> 7)
            i <- i - 1
        tweak.[0] <- tweak.[0] <<< 1
        if carry then
            tweak.[0] <- tweak.[0] ^^^ 0x87uy

    let private xtsBlockEncrypt (ks1: KeySchedule256) (tweak: byte[]) (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) : unit =
        let tmp = Array.zeroCreate<byte> 16
        let mutable i = 0
        while i < 16 do
            tmp.[i] <- src.[srcOff + i] ^^^ tweak.[i]
            i <- i + 1
        encryptBlock ks1 tmp 0 tmp 0
        i <- 0
        while i < 16 do
            dst.[dstOff + i] <- tmp.[i] ^^^ tweak.[i]
            i <- i + 1

    let private xtsBlockDecrypt (ks1: KeySchedule256) (tweak: byte[]) (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) : unit =
        let tmp = Array.zeroCreate<byte> 16
        let mutable i = 0
        while i < 16 do
            tmp.[i] <- src.[srcOff + i] ^^^ tweak.[i]
            i <- i + 1
        decryptBlock ks1 tmp 0 tmp 0
        i <- 0
        while i < 16 do
            dst.[dstOff + i] <- tmp.[i] ^^^ tweak.[i]
            i <- i + 1

    /// IEEE P1619-2007 AES-256-XTS encrypt (key1 = data key [0..31], key2 = tweak key [32..63]).
    /// Supports both block-aligned sectors AND non-multiple-of-16 lengths >= 16 via CTS.
    let xtsEncrypt (ks1: KeySchedule256) (ks2: KeySchedule256) (tweakIn: byte[]) (src: byte[]) (dst: byte[]) (len: int) : bool =
        if len < 16 || tweakIn.Length < 16 || src.Length < len || dst.Length < len then false
        else
            let t = Array.zeroCreate<byte> 16
            encryptBlock ks2 tweakIn 0 t 0
            let rem = len &&& 15
            let fullBytes = if rem = 0 then len else len - rem - 16
            let mutable off = 0
            while off < fullBytes do
                xtsBlockEncrypt ks1 t src off dst off
                xtsMulAlpha t
                off <- off + 16
            if rem <> 0 then
                // Ciphertext Stealing (IEEE 1619 Section 5.2)
                let cc = Array.zeroCreate<byte> 16
                xtsBlockEncrypt ks1 t src off cc 0
                let mutable i = 0
                while i < rem do
                    dst.[off + 16 + i] <- cc.[i]
                    i <- i + 1
                let pp = Array.zeroCreate<byte> 16
                i <- 0
                while i < rem do
                    pp.[i] <- src.[off + 16 + i]
                    i <- i + 1
                while i < 16 do
                    pp.[i] <- cc.[i]
                    i <- i + 1
                xtsMulAlpha t
                xtsBlockEncrypt ks1 t pp 0 dst off
            true

    /// IEEE P1619-2007 AES-256-XTS decrypt (with full CTS support for partial final blocks).
    let xtsDecrypt (ks1: KeySchedule256) (ks2: KeySchedule256) (tweakIn: byte[]) (src: byte[]) (dst: byte[]) (len: int) : bool =
        if len < 16 || tweakIn.Length < 16 || src.Length < len || dst.Length < len then false
        else
            let t = Array.zeroCreate<byte> 16
            encryptBlock ks2 tweakIn 0 t 0
            let rem = len &&& 15
            let fullBytes = if rem = 0 then len else len - rem - 16
            let mutable off = 0
            while off < fullBytes do
                xtsBlockDecrypt ks1 t src off dst off
                xtsMulAlpha t
                off <- off + 16
            if rem <> 0 then
                // Ciphertext Stealing decrypt (IEEE 1619 Section 5.3)
                let tLast = Array.zeroCreate<byte> 16
                let mutable i = 0
                while i < 16 do
                    tLast.[i] <- t.[i]
                    i <- i + 1
                xtsMulAlpha tLast
                let pp = Array.zeroCreate<byte> 16
                xtsBlockDecrypt ks1 tLast src off pp 0
                let cc = Array.zeroCreate<byte> 16
                i <- 0
                while i < rem do
                    cc.[i] <- src.[off + 16 + i]
                    dst.[off + 16 + i] <- pp.[i]
                    i <- i + 1
                while i < 16 do
                    cc.[i] <- pp.[i]
                    i <- i + 1
                xtsBlockDecrypt ks1 t cc 0 dst off
            true

// ---- Paravirt vmapple-aes MMIO + DMA Engine --------------------------------

[<Literal>]
let AES_VERSION = 0x00010000u

[<Literal>]
let AES_STATUS_READY = 0x01u
[<Literal>]
let AES_STATUS_DONE = 0x02u
[<Literal>]
let AES_STATUS_ERR_MODE = 0x04u
[<Literal>]
let AES_STATUS_ERR_LEN = 0x08u
[<Literal>]
let AES_STATUS_ERR_DMA = 0x10u

[<Literal>]
let AES_MAX_TRANSFER = 0x100000 // 1 MiB per single DMA command

// MMIO offsets
[<Literal>]
let OFF_VERSION = 0x000
[<Literal>]
let OFF_STATUS = 0x004
[<Literal>]
let OFF_INT_MASK = 0x008
[<Literal>]
let OFF_INT_STATUS = 0x00C
[<Literal>]
let OFF_CMD_CTRL = 0x010       // bits [1:0]=mode, bits [3:2]=keyslot, bit 8=go
[<Literal>]
let OFF_SRC_IPA_LO = 0x018
[<Literal>]
let OFF_SRC_IPA_HI = 0x01C
[<Literal>]
let OFF_DST_IPA_LO = 0x020
[<Literal>]
let OFF_DST_IPA_HI = 0x024
[<Literal>]
let OFF_LENGTH = 0x028
[<Literal>]
let OFF_IV_BASE = 0x030        // 16 bytes (0x030..0x03F)
[<Literal>]
let OFF_KEY_BASE = 0x040       // 64 bytes (0x040..0x07F): Key1 [0..31] + Key2 [32..63]
[<Literal>]
let OFF_DESC_IPA_LO = 0x080    // Command descriptor DMA submission
[<Literal>]
let OFF_DESC_IPA_HI = 0x084    // Writing HI executes the 112-byte descriptor at DESC_IPA!

type AesMode =
    | ModeCbcEncrypt
    | ModeCbcDecrypt
    | ModeXtsEncrypt
    | ModeXtsDecrypt

type AesKeySlot =
    | KeyExplicit
    | KeyUid
    | KeyGid0
    | KeyGid1

type AesInit =
    { Dma: GuestDma
      RaiseIrq: IrqSink
      UidKey64: byte[]
      Gid0Key64: byte[]
      Gid1Key64: byte[] }

type State =
    { Dma: GuestDma
      RaiseIrq: IrqSink
      UidKey64: byte[]
      Gid0Key64: byte[]
      Gid1Key64: byte[]
      mutable Status: uint32
      mutable IntMask: uint32
      mutable IntStatus: uint32
      mutable SrcIpaLo: uint32
      mutable SrcIpaHi: uint32
      mutable DstIpaLo: uint32
      mutable DstIpaHi: uint32
      mutable Length: uint32
      mutable DescIpaLo: uint32
      Iv: byte[]
      Key: byte[]
      mutable OpsCompleted: int64
      mutable BytesProcessed: int64 }

let private copyKey64 (src: byte[]) : byte[] =
    let out = Array.zeroCreate<byte> 64
    let n = if src.Length < 64 then src.Length else 64
    let mutable i = 0
    while i < n do
        out.[i] <- src.[i]
        i <- i + 1
    out

let defaultInit (dma: GuestDma) (raiseIrq: IrqSink) : AesInit =
    let makeDetKey (seed: byte) =
        let k = Array.zeroCreate<byte> 64
        let mutable i = 0
        while i < 64 do
            k.[i] <- byte ((int seed + i * 17) &&& 0xFF)
            i <- i + 1
        k
    { Dma = dma
      RaiseIrq = raiseIrq
      UidKey64 = makeDetKey 0xA1uy
      Gid0Key64 = makeDetKey 0xB2uy
      Gid1Key64 = makeDetKey 0xC3uy }

let create (init: AesInit) : State =
    { Dma = init.Dma
      RaiseIrq = init.RaiseIrq
      UidKey64 = copyKey64 init.UidKey64
      Gid0Key64 = copyKey64 init.Gid0Key64
      Gid1Key64 = copyKey64 init.Gid1Key64
      Status = AES_STATUS_READY
      IntMask = 0u
      IntStatus = 0u
      SrcIpaLo = 0u
      SrcIpaHi = 0u
      DstIpaLo = 0u
      DstIpaHi = 0u
      Length = 0u
      DescIpaLo = 0u
      Iv = Array.zeroCreate<byte> 16
      Key = Array.zeroCreate<byte> 64
      OpsCompleted = 0L
      BytesProcessed = 0L }

let decodeMode (raw: uint32) : AesMode =
    match raw &&& 3u with
    | 0u -> ModeCbcEncrypt
    | 1u -> ModeCbcDecrypt
    | 2u -> ModeXtsEncrypt
    | _ -> ModeXtsDecrypt

let decodeKeySlot (raw: uint32) : AesKeySlot =
    match (raw >>> 2) &&& 3u with
    | 0u -> KeyExplicit
    | 1u -> KeyUid
    | 2u -> KeyGid0
    | _ -> KeyGid1

let private selectKey (st: State) (slot: AesKeySlot) : byte[] =
    match slot with
    | KeyExplicit -> st.Key
    | KeyUid -> st.UidKey64
    | KeyGid0 -> st.Gid0Key64
    | KeyGid1 -> st.Gid1Key64

let private getU32Le (b: byte[]) (o: int) : uint32 =
    uint32 b.[o] ||| (uint32 b.[o + 1] <<< 8) ||| (uint32 b.[o + 2] <<< 16) ||| (uint32 b.[o + 3] <<< 24)

let private getU64Le (b: byte[]) (o: int) : uint64 =
    uint64 (getU32Le b o) ||| (uint64 (getU32Le b (o + 4)) <<< 32)

let private completeOp (st: State) (errFlags: uint32) : unit =
    st.Status <- AES_STATUS_READY ||| AES_STATUS_DONE ||| errFlags
    st.IntStatus <- st.IntStatus ||| 1u
    if (st.IntMask &&& 1u) <> 0u then
        st.RaiseIrq ()

/// Execute one paravirt AES operation over GuestDma using explicit parameters.
let execute (st: State) (mode: AesMode) (slot: AesKeySlot) (srcIpa: GuestIpa) (dstIpa: GuestIpa) (len: int) : bool =
    if len <= 0 || len > AES_MAX_TRANSFER then
        completeOp st AES_STATUS_ERR_LEN
        false
    else
        let isCbc = (mode = ModeCbcEncrypt || mode = ModeCbcDecrypt)
        if (isCbc && (len &&& 15) <> 0) || (not isCbc && len < 16) then
            completeOp st AES_STATUS_ERR_LEN
            false
        else
            let keyBytes = selectKey st slot
            let ks1 = AesCore.expandKey256 keyBytes 0
            if isCbc then
                // Stream CBC in bounded 4 KiB chunks so Cheney heap never allocates bulk buffers!
                let chunkBuf = Array.zeroCreate<byte> 4096
                let mutable off = 0
                let mutable ok = true
                while off < len && ok do
                    let chunk = if len - off < 4096 then len - off else 4096
                    let sIpa = addGuestIpa srcIpa (uint64 off)
                    let dIpa = addGuestIpa dstIpa (uint64 off)
                    if not (st.Dma.ReadBytes sIpa chunkBuf 0 chunk) then
                        ok <- false
                    else
                        let cryptOk =
                            match mode with
                            | ModeCbcEncrypt -> AesCore.cbcEncrypt ks1 st.Iv chunkBuf chunkBuf chunk
                            | _ -> AesCore.cbcDecrypt ks1 st.Iv chunkBuf chunkBuf chunk
                        if not cryptOk || not (st.Dma.WriteBytes dIpa chunkBuf 0 chunk) then
                            ok <- false
                        else
                            off <- off + chunk
                if ok then
                    st.OpsCompleted <- st.OpsCompleted + 1L
                    st.BytesProcessed <- st.BytesProcessed + int64 len
                    completeOp st 0u
                    true
                else
                    completeOp st AES_STATUS_ERR_DMA
                    false
            else
                // XTS operates on a data unit (sector, typically 512 or 4096 bytes)
                let ks2 = AesCore.expandKey256 keyBytes 32
                let unitBuf = Array.zeroCreate<byte> len
                if not (st.Dma.ReadBytes srcIpa unitBuf 0 len) then
                    completeOp st AES_STATUS_ERR_DMA
                    false
                else
                    let cryptOk =
                        match mode with
                        | ModeXtsEncrypt -> AesCore.xtsEncrypt ks1 ks2 st.Iv unitBuf unitBuf len
                        | _ -> AesCore.xtsDecrypt ks1 ks2 st.Iv unitBuf unitBuf len
                    if not cryptOk || not (st.Dma.WriteBytes dstIpa unitBuf 0 len) then
                        completeOp st AES_STATUS_ERR_DMA
                        false
                    else
                        st.OpsCompleted <- st.OpsCompleted + 1L
                        st.BytesProcessed <- st.BytesProcessed + int64 len
                        completeOp st 0u
                        true

/// Execute a 112-byte guest-memory AES command descriptor:
///   +0x00 cmdCtrl (u32)  +0x04 length (u32)  +0x08 srcIpa (u64)  +0x10 dstIpa (u64)
///   +0x18 iv/tweak (16B) +0x28 key (64B)     total = 104 bytes (padded to 112)
let private executeDescriptor (st: State) (descIpa: GuestIpa) : bool =
    let desc = Array.zeroCreate<byte> 112
    if not (st.Dma.ReadBytes descIpa desc 0 104) then
        completeOp st AES_STATUS_ERR_DMA
        false
    else
        let ctrl = getU32Le desc 0
        let len = int (getU32Le desc 4)
        let srcIpa = mkGuestIpa (getU64Le desc 8)
        let dstIpa = mkGuestIpa (getU64Le desc 16)
        let mutable i = 0
        while i < 16 do
            st.Iv.[i] <- desc.[24 + i]
            i <- i + 1
        i <- 0
        while i < 64 do
            st.Key.[i] <- desc.[40 + i]
            i <- i + 1
        let ok = execute st (decodeMode ctrl) (decodeKeySlot ctrl) srcIpa dstIpa len
        // Write back updated IV into descriptor (for CBC chaining)
        if ok then
            let _ = st.Dma.WriteBytes (addGuestIpa descIpa 24UL) st.Iv 0 16
            ()
        ok

let private readBytesWindow (buf: byte[]) (off: int) (size: int) : uint64 =
    let mutable v = 0UL
    let mutable i = 0
    while i < size do
        let idx = off + i
        let b = if idx >= 0 && idx < buf.Length then uint64 buf.[idx] else 0UL
        v <- v ||| (b <<< (i * 8))
        i <- i + 1
    v

let private writeBytesWindow (buf: byte[]) (off: int) (size: int) (value: uint64) : unit =
    let mutable i = 0
    while i < size do
        let idx = off + i
        if idx >= 0 && idx < buf.Length then
            buf.[idx] <- byte ((value >>> (i * 8)) &&& 0xFFUL)
        i <- i + 1

let mmioRead (st: State) (off: int) (size: int) : uint64 =
    let sz = if size < 1 then 1 elif size > 8 then 8 else size
    if off = OFF_VERSION then uint64 AES_VERSION
    elif off = OFF_STATUS then uint64 st.Status
    elif off = OFF_INT_MASK then uint64 st.IntMask
    elif off = OFF_INT_STATUS then uint64 st.IntStatus
    elif off = OFF_SRC_IPA_LO then uint64 st.SrcIpaLo
    elif off = OFF_SRC_IPA_HI then uint64 st.SrcIpaHi
    elif off = OFF_DST_IPA_LO then uint64 st.DstIpaLo
    elif off = OFF_DST_IPA_HI then uint64 st.DstIpaHi
    elif off = OFF_LENGTH then uint64 st.Length
    elif off >= OFF_IV_BASE && off < OFF_IV_BASE + 16 then readBytesWindow st.Iv (off - OFF_IV_BASE) sz
    elif off >= OFF_KEY_BASE && off < OFF_KEY_BASE + 64 then readBytesWindow st.Key (off - OFF_KEY_BASE) sz
    else 0UL

let mmioWrite (st: State) (off: int) (size: int) (value: uint64) : unit =
    let sz = if size < 1 then 1 elif size > 8 then 8 else size
    let v32 = uint32 (value &&& 0xFFFFFFFFUL)
    if off = OFF_INT_MASK then st.IntMask <- v32
    elif off = OFF_INT_STATUS then st.IntStatus <- st.IntStatus &&& ~~~v32
    elif off = OFF_SRC_IPA_LO then
        st.SrcIpaLo <- v32
        if sz = 8 then st.SrcIpaHi <- uint32 (value >>> 32)
    elif off = OFF_SRC_IPA_HI then st.SrcIpaHi <- v32
    elif off = OFF_DST_IPA_LO then
        st.DstIpaLo <- v32
        if sz = 8 then st.DstIpaHi <- uint32 (value >>> 32)
    elif off = OFF_DST_IPA_HI then st.DstIpaHi <- v32
    elif off = OFF_LENGTH then st.Length <- v32
    elif off >= OFF_IV_BASE && off < OFF_IV_BASE + 16 then writeBytesWindow st.Iv (off - OFF_IV_BASE) sz value
    elif off >= OFF_KEY_BASE && off < OFF_KEY_BASE + 64 then writeBytesWindow st.Key (off - OFF_KEY_BASE) sz value
    elif off = OFF_CMD_CTRL then
        if (v32 &&& 0x100u) <> 0u then
            let srcIpa = mkGuestIpa (uint64 st.SrcIpaLo ||| (uint64 st.SrcIpaHi <<< 32))
            let dstIpa = mkGuestIpa (uint64 st.DstIpaLo ||| (uint64 st.DstIpaHi <<< 32))
            execute st (decodeMode v32) (decodeKeySlot v32) srcIpa dstIpa (int st.Length) |> ignore
    elif off = OFF_DESC_IPA_LO then
        st.DescIpaLo <- v32
        if sz = 8 then
            executeDescriptor st (mkGuestIpa value) |> ignore
    elif off = OFF_DESC_IPA_HI then
        let descIpa = mkGuestIpa (uint64 st.DescIpaLo ||| (uint64 v32 <<< 32))
        executeDescriptor st descIpa |> ignore
