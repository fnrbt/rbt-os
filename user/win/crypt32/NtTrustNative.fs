module NtTrustNative

open Fsssl

// Native X.509 signature primitives for NtTrust over rbt-crypto intrinsics.
// Same adapter as user/browser/WebTls.fs primVerifier; signatures only.
// No ambient trust: roots and clock come solely from the caller of create.

let private align16 n = (n + 15) &&& ~~~15

let private withBuf (size: int) (f: KPtr -> 'T) : 'T =
    let h = cryptoCtxNew (max 64 size)
    if bufRaw h = 0 then failwith "nttrust: out of buffer memory"
    try
        f (bufAddrK h)
    finally
        cryptoCtxFree h

let private copyIn (dst: KPtr) (off: int) (src: byte[]) (srcOff: int) (len: int) =
    for i = 0 to len - 1 do
        kWr8 dst ((off + i) * 1<bytes>) (int src.[srcOff + i])

let private copyOut (src: KPtr) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) =
    for i = 0 to len - 1 do
        dst.[dstOff + i] <- byte (kRd8 src ((srcOff + i) * 1<bytes>))

let private digestSize alg =
    match alg with
    | 1 -> 20
    | 2 -> 28
    | 3 -> 32
    | 4 -> 48
    | 5 -> 64
    | _ -> failwith "nttrust: unknown hash algorithm"

let private hashBytes alg (data: byte[]) : byte[] =
    let feat = cryptoFeatures ()
    let outLen = digestSize alg
    let dataOff = 0
    let outOff = align16 data.Length
    withBuf (outOff + outLen) (fun b ->
        if data.Length > 0 then copyIn b dataOff data 0 data.Length
        let got = cryptoHash alg (kRaw (kAdd b (outOff * 1<bytes>))) (kRaw (kAdd b (dataOff * 1<bytes>))) data.Length feat
        if got <> outLen then failwith "nttrust: hash failed"
        let out = Array.zeroCreate<byte> outLen
        copyOut b outOff out 0 outLen
        out)

let private verifyEc coordLen verifyFn (point: byte[]) (digest: byte[]) (rawSig: byte[]) : bool =
    if point.Length <> 1 + 2 * coordLen || point.[0] <> 4uy || rawSig.Length <> 2 * coordLen then false
    elif digest.Length <> 32 && digest.Length <> 48 && digest.Length <> 64 then false
    else
        let sigOff = 0
        let pubOff = align16 (2 * coordLen)
        let hashOff = pubOff + align16 (2 * coordLen)
        withBuf (hashOff + digest.Length) (fun b ->
            copyIn b sigOff rawSig 0 rawSig.Length
            copyIn b pubOff point 1 (2 * coordLen)
            copyIn b hashOff digest 0 digest.Length
            verifyFn (kRaw (kAdd b (sigOff * 1<bytes>)))
                     (kRaw (kAdd b (pubOff * 1<bytes>)))
                     (kRaw (kAdd b (hashOff * 1<bytes>)))
                     digest.Length = 1)

let private verifyRsa (pss: bool) (alg: int) (modulus: byte[]) (exponent: int) (digest: byte[]) (signature: byte[]) : bool =
    if alg < 3 || alg > 5 || digest.Length <> digestSize alg
       || modulus.Length < 256 || modulus.Length > 512 || signature.Length <> modulus.Length
       || (modulus.Length = 256 && modulus.[0] < 0x80uy)
       || exponent < 3 || exponent % 2 = 0 then false
    else
        let feat = cryptoFeatures ()
        let sigOff = 0
        let modOff = align16 signature.Length
        let hashOff = modOff + align16 modulus.Length
        withBuf (hashOff + digest.Length) (fun b ->
            copyIn b sigOff signature 0 signature.Length
            copyIn b modOff modulus 0 modulus.Length
            copyIn b hashOff digest 0 digest.Length
            let sp = kRaw (kAdd b (sigOff * 1<bytes>))
            let mp = kRaw (kAdd b (modOff * 1<bytes>))
            let hp = kRaw (kAdd b (hashOff * 1<bytes>))
            if pss then
                cryptoRsaPssVerify sp signature.Length mp modulus.Length exponent hp alg alg digest.Length feat = 1
            else
                cryptoRsaPkcs1Verify sp signature.Length mp modulus.Length exponent hp alg = 1)

/// Built where it is used. A module value is empty in a spawned process unless the compiler can
/// see that the process's entry function reaches it, and the desktop's grant arrives as a closure.
let makeVerifier () : X509.PrimitiveVerifier =
    { Hash = hashBytes
      VerifyP256 = verifyEc 32 cryptoP256EcdsaVerify
      VerifyP384 = verifyEc 48 cryptoP384EcdsaVerify
      VerifyP521 = verifyEc 66 cryptoP521EcdsaVerify
      VerifyRsa = verifyRsa }

/// Build a trust grant from the caller's explicit clock and DER roots.
let create (clock: unit -> int64) (roots: byte[][]) : NtTrust.Grant option =
    NtTrust.create (makeVerifier ()) clock roots
