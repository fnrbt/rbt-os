/// Reference implementations (oracles) built from .NET / BouncyCastle.
module CryptoTest.Ref

open System
open System.Security.Cryptography

let hex (s: string) =
    let s = s.Replace(" ", "").Replace("\n", "").Replace("\r", "")
    Convert.FromHexString s
let toHex (b: byte[]) = Convert.ToHexString(b).ToLowerInvariant()
let ascii (s: string) = Text.Encoding.ASCII.GetBytes s

let digestLen alg = match alg with 1 -> 20 | 2 -> 28 | 3 -> 32 | 4 -> 48 | 5 -> 64 | _ -> 0
let algName alg = match alg with 1 -> "SHA-1" | 2 -> "SHA-224" | 3 -> "SHA-256" | 4 -> "SHA-384" | 5 -> "SHA-512" | _ -> "?"

let private bcDigest alg : Org.BouncyCastle.Crypto.IDigest =
    match alg with
    | 1 -> Org.BouncyCastle.Crypto.Digests.Sha1Digest()
    | 2 -> Org.BouncyCastle.Crypto.Digests.Sha224Digest()
    | 3 -> Org.BouncyCastle.Crypto.Digests.Sha256Digest()
    | 4 -> Org.BouncyCastle.Crypto.Digests.Sha384Digest()
    | _ -> Org.BouncyCastle.Crypto.Digests.Sha512Digest()

let hash alg (data: byte[]) : byte[] =
    match alg with
    | 1 -> SHA1.HashData data
    | 3 -> SHA256.HashData data
    | 4 -> SHA384.HashData data
    | 5 -> SHA512.HashData data
    | _ ->
        let d = bcDigest alg
        d.BlockUpdate(data, 0, data.Length)
        let o = Array.zeroCreate (d.GetDigestSize())
        d.DoFinal(o, 0) |> ignore
        o

let hmac alg (key: byte[]) (data: byte[]) : byte[] =
    match alg with
    | 1 -> HMACSHA1.HashData(key, data)
    | 3 -> HMACSHA256.HashData(key, data)
    | 4 -> HMACSHA384.HashData(key, data)
    | 5 -> HMACSHA512.HashData(key, data)
    | _ ->
        let h = Org.BouncyCastle.Crypto.Macs.HMac(bcDigest alg)
        h.Init(Org.BouncyCastle.Crypto.Parameters.KeyParameter(key))
        h.BlockUpdate(data, 0, data.Length)
        let o = Array.zeroCreate (h.GetMacSize())
        h.DoFinal(o, 0) |> ignore
        o

let hashName alg =
    match alg with
    | 1 -> HashAlgorithmName.SHA1 | 3 -> HashAlgorithmName.SHA256
    | 4 -> HashAlgorithmName.SHA384 | 5 -> HashAlgorithmName.SHA512
    | _ -> failwith "no .NET name"

let hkdfExtract alg (salt: byte[]) (ikm: byte[]) =
    if alg = 2 then hmac alg (if salt.Length = 0 then Array.zeroCreate 28 else salt) ikm
    else HKDF.Extract(hashName alg, ikm, salt)

let hkdfExpand alg (prk: byte[]) (len: int) (info: byte[]) =
    // generic RFC 5869 expand (also covers SHA-224 and short PRKs)
    let hl = digestLen alg
    let out = Array.zeroCreate len
    let mutable t = [||]
    let mutable pos = 0
    let mutable i = 1
    while pos < len do
        t <- hmac alg prk (Array.concat [ t; info; [| byte i |] ])
        let n = min hl (len - pos)
        Array.blit t 0 out pos n
        pos <- pos + n
        i <- i + 1
    out

let pbkdf2 alg (pass: byte[]) (salt: byte[]) (iters: int) (len: int) =
    if alg = 2 then
        let g = Org.BouncyCastle.Crypto.Generators.Pkcs5S2ParametersGenerator(bcDigest 2)
        g.Init(pass, salt, iters)
        (g.GenerateDerivedMacParameters(len * 8) :?> Org.BouncyCastle.Crypto.Parameters.KeyParameter).GetKey()
    else Rfc2898DeriveBytes.Pbkdf2(pass, salt, iters, hashName alg, len)

/// IEEE 802.11-2020 12.7.1.2 PRF (HMAC-SHA-1), length in bytes
let wlanPrf (key: byte[]) (label: byte[]) (data: byte[]) (len: int) =
    let out = Collections.Generic.List<byte>()
    let mutable i = 0
    while out.Count < len do
        out.AddRange(HMACSHA1.HashData(key, Array.concat [ label; [| 0uy |]; data; [| byte i |] ]))
        i <- i + 1
    out.GetRange(0, len).ToArray()

/// IEEE 802.11-2020 12.7.1.7.2 KDF, length in bits
let wlanKdf alg (key: byte[]) (label: byte[]) (ctx: byte[]) (bits: int) =
    let le16 (v: int) = [| byte v; byte (v >>> 8) |]
    let nbytes = (bits + 7) / 8
    let out = Collections.Generic.List<byte>()
    let mutable i = 1
    while out.Count < nbytes do
        out.AddRange(hmac alg key (Array.concat [ le16 i; label; ctx; le16 bits ]))
        i <- i + 1
    let r = out.GetRange(0, nbytes).ToArray()
    if bits % 8 <> 0 then r.[nbytes - 1] <- r.[nbytes - 1] &&& byte (0xFF00 >>> (bits % 8))
    r
