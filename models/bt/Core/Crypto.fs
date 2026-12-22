/// Bluetooth security functions.  Every function takes and returns byte
/// arrays in the specification's notation (most significant octet first);
/// HCI/SMP/LMP fields are little endian, convert with Bt.rev.
///   BR/EDR Secure Simple Pairing with P-256 (Core 5.3 Vol 2 Part H 7.7):
///     f1, g, f2, f3 (HMAC-SHA-256), h4/h5 (Secure Connections authentication).
///   LE Secure Connections (Vol 3 Part H 2.2): AES-CMAC, f4, f5, f6, g2,
///   plus e (AES-128) and the legacy c1/s1 and ah (RPA hash).
///   P-256 ECDH with deterministic private keys (from the model PRNG).
namespace FakeBt

open System
open System.Security.Cryptography

module Bt =
    let rev (b: byte[]) = Array.rev b
    let cat (xs: byte[] list) = Array.concat xs

    /// e: AES-128 encrypt one block (key, plaintext MSB first).
    let e (key: byte[]) (plain: byte[]) =
        use aes = Aes.Create()
        aes.Key <- key
        aes.EncryptEcb(plain, PaddingMode.None)

    let private xor (a: byte[]) (b: byte[]) = Array.map2 (^^^) a b
    let private shl1 (b: byte[]) =
        let r = Array.zeroCreate<byte> 16
        for i in 0 .. 15 do
            r.[i] <- byte ((int b.[i] <<< 1) ||| (if i < 15 then int b.[i + 1] >>> 7 else 0))
        r
    /// AES-CMAC (RFC 4493).
    let cmac (key: byte[]) (msg: byte[]) =
        let l = e key (Array.zeroCreate 16)
        let rb = Array.init 16 (fun i -> if i = 15 then 0x87uy else 0uy)
        let k1 = if l.[0] &&& 0x80uy = 0uy then shl1 l else xor (shl1 l) rb
        let k2 = if k1.[0] &&& 0x80uy = 0uy then shl1 k1 else xor (shl1 k1) rb
        let n = max 1 ((msg.Length + 15) / 16)
        let complete = msg.Length > 0 && msg.Length % 16 = 0
        let last =
            if complete then xor (msg.[(n - 1) * 16 .. n * 16 - 1]) k1
            else
                let p = Array.zeroCreate<byte> 16
                let rem = msg.Length - (n - 1) * 16
                Array.blit msg ((n - 1) * 16) p 0 rem
                p.[rem] <- 0x80uy
                xor p k2
        let mutable x = Array.zeroCreate<byte> 16
        for i in 0 .. n - 2 do
            x <- e key (xor x msg.[i * 16 .. i * 16 + 15])
        e key (xor x last)

    // ---------------------------------------------------------------- LE SC
    let f4 (u: byte[]) (v: byte[]) (x: byte[]) (z: byte) = cmac x (cat [ u; v; [| z |] ])
    let private salt = Hex.parse "6C888391AAF5A53860370BDB5A6083BE"
    /// f5 -> (MacKey, LTK).  a1/a2 are 7 bytes: address type || BD_ADDR (MSB first).
    let f5 (w: byte[]) (n1: byte[]) (n2: byte[]) (a1: byte[]) (a2: byte[]) =
        let t = cmac salt w
        let one (ctr: byte) = cmac t (cat [ [| ctr |]; Hex.parse "62746c65"; n1; n2; a1; a2; [| 1uy; 0uy |] ])
        one 0uy, one 1uy
    let f6 (w: byte[]) (n1: byte[]) (n2: byte[]) (r: byte[]) (iocap: byte[]) (a1: byte[]) (a2: byte[]) =
        cmac w (cat [ n1; n2; r; iocap; a1; a2 ])
    /// g2 -> 32-bit value; the 6-digit number is value % 1000000.
    let g2 (u: byte[]) (v: byte[]) (x: byte[]) (y: byte[]) =
        let m = cmac x (cat [ u; v; y ])
        (uint32 m.[12] <<< 24) ||| (uint32 m.[13] <<< 16) ||| (uint32 m.[14] <<< 8) ||| uint32 m.[15]
    /// Legacy c1 (confirm), MSB-first inputs; pres/preq are 7 bytes, ia/ra 6 bytes.
    /// h6 (CTKD link key conversion), MSB-first.
    let h6 (w: byte[]) (keyId: byte[]) = cmac w keyId
    let c1 (k: byte[]) (r: byte[]) (pres: byte[]) (preq: byte[]) (iat: byte) (ia: byte[]) (rat: byte) (ra: byte[]) =
        let p1 = cat [ pres; preq; [| rat; iat |] ]
        let p2 = cat [ [| 0uy; 0uy; 0uy; 0uy |]; ia; ra ]
        e k (xor (e k (xor r p1)) p2)
    let s1 (k: byte[]) (r1: byte[]) (r2: byte[]) = e k (cat [ r1.[8..15]; r2.[8..15] ])
    /// ah: random address hash (24 bits) from IRK and prand (3 bytes MSB first).
    let ah (irk: byte[]) (r: byte[]) =
        let x = e irk (cat [ Array.zeroCreate 13; r ])
        x.[13..15]

    // ------------------------------------------------------- BR/EDR SSP P-256
    let private hmac (key: byte[]) (msg: byte[]) = HMACSHA256.HashData(key, msg)
    let private top128 (h: byte[]) = h.[0..15]
    let f1 (u: byte[]) (v: byte[]) (x: byte[]) (z: byte) = top128 (hmac x (cat [ u; v; [| z |] ]))
    /// g -> 32-bit value (SHA-256 of U||V||X||Y mod 2^32).
    let g (u: byte[]) (v: byte[]) (x: byte[]) (y: byte[]) =
        let h = SHA256.HashData(cat [ u; v; x; y ])
        (uint32 h.[28] <<< 24) ||| (uint32 h.[29] <<< 16) ||| (uint32 h.[30] <<< 8) ||| uint32 h.[31]
    /// f2 -> link key; a1/a2 are 6-byte BD_ADDRs (MSB first).
    let f2 (w: byte[]) (n1: byte[]) (n2: byte[]) (a1: byte[]) (a2: byte[]) =
        top128 (hmac w (cat [ n1; n2; Hex.parse "62746c6b"; a1; a2 ]))
    let f3 (w: byte[]) (n1: byte[]) (n2: byte[]) (r: byte[]) (iocap: byte[]) (a1: byte[]) (a2: byte[]) =
        top128 (hmac w (cat [ n1; n2; r; iocap; a1; a2 ]))
    /// h4 -> device authentication key (keyID "btdk").
    let h4 (t: byte[]) (a1: byte[]) (a2: byte[]) = top128 (hmac t (cat [ Hex.parse "6274646b"; a1; a2 ]))
    /// h5 -> (SRES_master, SRES_slave, ACO).
    let h5 (w: byte[]) (r1: byte[]) (r2: byte[]) =
        let h = top128 (hmac w (cat [ r1; r2 ]))
        h.[0..3], h.[4..7], h.[8..15]

/// One P-256 key pair; public key coordinates MSB first (32 bytes each).
type P256Key(priv: byte[]) =
    let ec = ECDiffieHellman.Create()
    do
        let p = ECParameters(Curve = ECCurve.NamedCurves.nistP256, D = priv)
        ec.ImportParameters p
    let q = ec.ExportParameters(false).Q
    member _.X : byte[] = q.X
    member _.Y : byte[] = q.Y
    /// DHKey (x coordinate of the shared point, MSB first); None for a point
    /// that is not on the curve (the peer sent an invalid key).
    member _.DhKey(px: byte[], py: byte[]) : byte[] option =
        try
            use other = ECDiffieHellman.Create()
            other.ImportParameters(ECParameters(Curve = ECCurve.NamedCurves.nistP256, Q = ECPoint(X = px, Y = py)))
            Some (ec.DeriveRawSecretAgreement(other.PublicKey))
        with _ -> None
    /// A fresh key from the model PRNG (private scalar reduced below n).
    static member Generate(rng: Prng) =
        let mutable d = rng.Bytes 32
        d.[0] <- d.[0] &&& 0x7Fuy          // < n (n = 0xFFFFFFFF00000000...)
        if Array.forall ((=) 0uy) d then d.[31] <- 1uy
        P256Key(d)
