/// Module 2: Pure-F# `crypt32.dll` + `dnsapi.dll` + `iphlpapi.dll` + `winhttp.dll`.
///
/// 100% pure F# (ZERO C production code):
///   - `crypt32.dll`: Wired directly to `NtTrust` + `Fsssl.X509` + `rbt-crypto` native
///     primitives (fail-closed on untrusted roots — ZERO ambient OS root store!), plus
///     DPAPI (`CryptProtectData` / `CryptUnprotectData`) using per-capability-domain
///     AES-256-GCM keys via off-heap `EnvBuf`!
///   - `dnsapi.dll`: Capability-gated on `Net/1` DNS grant (`NetCapDns`); off-heap `EnvBuf`
///     `DNS_RECORD` lists freed cleanly by `DnsRecordListFree`.
///   - `iphlpapi.dll`: Capability-gated on `Net/1` Interface grant (`NetCapIfaces`); returns
///     ONLY granted `Net/1` interfaces and fails closed when not granted.
///   - `winhttp.dll`: Capability-gated on `Net/1` HTTP/TLS grant (`NetCapHttp`) + REAL
///     `rbt-tls` (`Fsssl.Connection`) TLS 1.3 handshake with `NtTrust` verification +
///     off-heap `EnvBuf` response streaming!
module Win10NetCrypto

open System
open EnvironmentBuffers
open NtPal
open Fsssl
open Fsssl.Constants
open Fsssl.Crypto
open Fsssl.Connection

// ============================================================================
// Native rbt-crypto Intrinsics (RBT_NT) vs Hosted .NET BCL (FSI)
// ============================================================================

#if RBT_NT

type private CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("crypto_cpu_features")>]
let private cryptoCpuFeatures () : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_rand_fill")>]
let private cryptoRandFill (out: int64) (len: int) (useSeed: int) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_hash")>]
let private cryptoHash (alg: int) (out: int64) (data: int64) (len: int) (feat: int) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_hmac")>]
let private cryptoHmac (alg: int) (out: int64) (key: int64) (keyLen: int) (msg: int64) (msgLen: int) (feat: int) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_aes_init")>]
let private cryptoAesInit (ctx: int64) (key: int64) (keyLen: int) (feat: int) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_aes_gcm_encrypt")>]
let private cryptoAesGcmEncrypt (ctx: int64) (iv: int64) (ivLen: int) (aad: int64) (aadLen: int)
                                (inp: int64) (out: int64) (len: int) (tag: int64) (tagLen: int) (feat: int) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_aes_gcm_decrypt")>]
let private cryptoAesGcmDecrypt (ctx: int64) (iv: int64) (ivLen: int) (aad: int64) (aadLen: int)
                                (inp: int64) (out: int64) (len: int) (tag: int64) (tagLen: int) (feat: int) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_chacha20_poly1305_encrypt")>]
let private cryptoChacha20Poly1305Encrypt (key: int64) (nonce: int64) (aad: int64) (aadLen: int)
                                          (inp: int64) (out: int64) (len: int) (tag: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_chacha20_poly1305_decrypt")>]
let private cryptoChacha20Poly1305Decrypt (key: int64) (nonce: int64) (aad: int64) (aadLen: int)
                                          (inp: int64) (out: int64) (len: int) (tag: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_x25519")>]
let private cryptoX25519 (out: int64) (scalar: int64) (u: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_x25519_base")>]
let private cryptoX25519Base (out: int64) (scalar: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_p256_scalar_check")>]
let private cryptoP256ScalarCheck (s: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_p256_base_mul")>]
let private cryptoP256BaseMul (out: int64) (scalar: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_p256_mul")>]
let private cryptoP256Mul (out: int64) (scalar: int64) (point: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_p256_ecdsa_verify")>]
let private cryptoP256EcdsaVerify (sigIn: int64) (pub: int64) (hash: int64) (hashLen: int) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_p256_ecdsa_sign")>]
let private cryptoP256EcdsaSign (sigOut: int64) (scalar: int64) (digest: int64) (digestLen: int) (feat: int) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_p384_scalar_check")>]
let private cryptoP384ScalarCheck (s: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_p384_base_mul")>]
let private cryptoP384BaseMul (out: int64) (scalar: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_p384_mul")>]
let private cryptoP384Mul (out: int64) (scalar: int64) (point: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_p384_ecdsa_verify")>]
let private cryptoP384EcdsaVerify (sigIn: int64) (pub: int64) (hash: int64) (hashLen: int) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_p521_ecdsa_verify")>]
let private cryptoP521EcdsaVerify (sigIn: int64) (pub: int64) (hash: int64) (hashLen: int) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_rsa_pkcs1_verify")>]
let private cryptoRsaPkcs1Verify (sigIn: int64) (sigLen: int) (n: int64) (nLen: int) (e: int) (hash: int64) (hashAlg: int) : int = failwith "intrinsic"

[<CompilerIntrinsic("crypto_rsa_pss_verify")>]
let private cryptoRsaPssVerify (sigIn: int64) (sigLen: int) (n: int64) (nLen: int) (e: int) (mHash: int64)
                               (hashAlg: int) (mgfAlg: int) (sLen: int) (feat: int) : int = failwith "intrinsic"

#else
open System.Security.Cryptography
#endif

// ============================================================================
// Constants (Exact Win64 SDK Values)
// ============================================================================

// Net/1 Capability Bitmask (default = 0 = fail-closed!)
[<Literal>]
let NetCapNone = 0L
[<Literal>]
let NetCapDns = 0x01L
[<Literal>]
let NetCapIfaces = 0x02L
[<Literal>]
let NetCapHttp = 0x04L
[<Literal>]
let NetCapTls = 0x08L
[<Literal>]
let NetCapAll = 0x0FL

// Crypt32 constants
[<Literal>]
let X509AsnEncoding = 0x00000001L
[<Literal>]
let Pkcs7AsnEncoding = 0x00010000L
[<Literal>]
let CertStoreProvMemory = 2L
[<Literal>]
let CertStoreProvSystemW = 10L
[<Literal>]
let CertStoreAddNew = 1L
[<Literal>]
let CertStoreAddUseExisting = 2L
[<Literal>]
let CertStoreAddReplaceExisting = 3L
[<Literal>]
let CertStoreAddAlways = 4L

[<Literal>]
let CertFindAny = 0L
[<Literal>]
let CertFindSha1Hash = 0x00010000L
[<Literal>]
let CertFindSubjectStrW = 0x00080007L
[<Literal>]
let CertFindExisting = 0x000D0000L

[<Literal>]
let CertNameSimpleDisplayType = 4L
[<Literal>]
let CertNameIssuerFlag = 0x00000001L

[<Literal>]
let CertTrustNoError = 0x00000000
[<Literal>]
let CertTrustIsNotTimeValid = 0x00000001
[<Literal>]
let CertTrustIsNotSignatureValid = 0x00000008
[<Literal>]
let CertTrustIsUntrustedRoot = 0x00000020
[<Literal>]
let CertTrustIsPartialChain = 0x00010000

[<Literal>]
let CertChainPolicyBase = 1L
[<Literal>]
let CertChainPolicySsl = 4L

[<Literal>]
let CryptENotFound = -2146885628         // 0x80092004
[<Literal>]
let CertEExpired = -2146762495           // 0x800B0101
[<Literal>]
let CertEUntrustedRoot = -2146762487     // 0x800B0109
[<Literal>]
let CertECnNoMatch = -2146762481         // 0x800B010F
[<Literal>]
let ErrorBufferOverflow = 111
[<Literal>]
let ErrorNoDataNet = 232

// DNS constants
[<Literal>]
let DnsTypeA = 1
[<Literal>]
let DnsTypeCname = 5
[<Literal>]
let DnsTypeTxt = 16
[<Literal>]
let DnsTypeAaaa = 28
[<Literal>]
let DnsErrorRcodeNameError = 9003

// WinHTTP constants
[<Literal>]
let WinHttpAccessTypeDefaultProxy = 0L
[<Literal>]
let WinHttpAccessTypeNoProxy = 1L
[<Literal>]
let WinHttpFlagSecure = 0x00800000L

[<Literal>]
let WinHttpQueryContentLength = 5L
[<Literal>]
let WinHttpQueryContentType = 1L
[<Literal>]
let WinHttpQueryStatusCode = 19L
[<Literal>]
let WinHttpQueryRawHeadersCrlf = 22L
[<Literal>]
let WinHttpQueryCustom = 65535L
[<Literal>]
let WinHttpQueryFlagNumber = 0x20000000L

[<Literal>]
let ErrorWinHttpTimeout = 12002
[<Literal>]
let ErrorWinHttpNameNotResolved = 12007
[<Literal>]
let ErrorWinHttpCannotConnect = 12029
[<Literal>]
let ErrorWinHttpHeaderNotFound = 12150
[<Literal>]
let ErrorWinHttpSecureFailure = 12175

[<Literal>]
let DefaultClockSec = 1767000000L // 2025-12-29 UTC

// ============================================================================
// Raw Byte / String & Tracked Off-Heap Allocation Registry (`LocalFree`)
// ============================================================================

let private readU8 (a: int64) : int = ptrRead8 a &&& 0xFF
let private readU16 (a: int64) : int = ptrRead16 a &&& 0xFFFF

let private copyRawToBytes (srcAddr: int64) (len: int) : byte[] =
    if len <= 0 || srcAddr = 0L then [||]
    else
        let arr = Array.zeroCreate<byte> len
        let mutable i = 0
        while i < len do
            arr.[i] <- byte (readU8 (srcAddr + int64 i))
            i <- i + 1
        arr

let private copyBytesToRaw (src: byte[]) (srcOff: int) (dstAddr: int64) (len: int) : unit =
    let mutable i = 0
    while i < len do
        ptrWrite8 (dstAddr + int64 i) (int src.[srcOff + i])
        i <- i + 1

let private readWideString (ptr: int64) (maxChars: int) : string =
    if ptr = 0L then ""
    else
        let mutable len = 0
        while len < maxChars && readU16 (ptr + int64 len * 2L) <> 0 do len <- len + 1
        let cs = Array.zeroCreate<char> len
        let mutable i = 0
        while i < len do
            cs.[i] <- char (readU16 (ptr + int64 i * 2L))
            i <- i + 1
        String(cs)

let private readUtf8String (ptr: int64) (maxBytes: int) : string =
    if ptr = 0L then ""
    else
        let mutable len = 0
        while len < maxBytes && readU8 (ptr + int64 len) <> 0 do len <- len + 1
        let cs = Array.zeroCreate<char> len
        let mutable i = 0
        while i < len do
            cs.[i] <- char (readU8 (ptr + int64 i))
            i <- i + 1
        String(cs)

let private writeAsciiStr (dst: int64) (cap: int) (s: string) : int =
    if dst = 0L || cap <= 0 then 0
    else
        let n = min s.Length (cap - 1)
        let mutable i = 0
        while i < n do
            ptrWrite8 (dst + int64 i) (int s.[i] &&& 0xFF)
            i <- i + 1
        ptrWrite8 (dst + int64 n) 0
        n

let private writeWideStr (dst: int64) (capChars: int) (s: string) : int =
    if dst = 0L || capChars <= 0 then 0
    else
        let n = min s.Length (capChars - 1)
        let mutable i = 0
        while i < n do
            ptrWrite16 (dst + int64 i * 2L) (int s.[i])
            i <- i + 1
        ptrWrite16 (dst + int64 n * 2L) 0
        n

let private strEqIgnoreCase (a: string) (b: string) : bool =
    if a.Length <> b.Length then false
    else
        let mutable i = 0
        let mutable eq = true
        while i < a.Length && eq do
            if toLowerAscii (int a.[i]) <> toLowerAscii (int b.[i]) then eq <- false
            i <- i + 1
        eq

let private strContainsIgnoreCase (haystack: string) (needle: string) : bool =
    if needle.Length = 0 then true
    elif needle.Length > haystack.Length then false
    else
        let mutable found = false
        let mutable i = 0
        while i <= haystack.Length - needle.Length && not found do
            let mutable j = 0
            let mutable m = true
            while j < needle.Length && m do
                if toLowerAscii (int haystack.[i + j]) <> toLowerAscii (int needle.[j]) then m <- false
                j <- j + 1
            if m then found <- true
            i <- i + 1
        found

/// Shared off-heap `LocalAlloc`/`LocalFree` registry backed by `EnvBuf` (zero leaks!).
[<NoEquality; NoComparison>]
type private LocalAllocEntry = {
    mutable Active: bool
    mutable Addr: int64
    mutable Buf: BufRef option
}

let mutable private localAllocs : LocalAllocEntry[] = Array.init 64 (fun _ -> { Active = false; Addr = 0L; Buf = None })
let mutable private localAllocCount = 0

let allocLocalOffHeap (bytes: int64) : int64 =
    let sz = max 8L bytes
    match allocRaw sz with
    | None -> 0L
    | Some b ->
        let p = addr b
        palLockEnter ()
        let mutable slot = -1
        let mutable i = 0
        while i < localAllocCount && slot < 0 do
            if not localAllocs.[i].Active then slot <- i
            i <- i + 1
        if slot < 0 then
            if localAllocCount = localAllocs.Length then
                let old = localAllocs.Length
                localAllocs <- Array.init (old * 2) (fun idx ->
                    if idx < old then localAllocs.[idx] else { Active = false; Addr = 0L; Buf = None })
            slot <- localAllocCount
            localAllocCount <- localAllocCount + 1
        localAllocs.[slot].Active <- true
        localAllocs.[slot].Addr <- p
        localAllocs.[slot].Buf <- Some b
        palLockExit ()
        p

let localFreeOffHeap (ptr: int64) : int64 =
    if ptr = 0L then 0L
    else
        palLockEnter ()
        let mutable found = -1
        let mutable i = 0
        while i < localAllocCount && found < 0 do
            if localAllocs.[i].Active && localAllocs.[i].Addr = ptr then found <- i
            i <- i + 1
        if found >= 0 then
            match localAllocs.[found].Buf with
            | Some b ->
                fillBytes b 0L (length b) 0uy |> ignore
                release b
            | None -> ()
            localAllocs.[found].Active <- false
            localAllocs.[found].Addr <- 0L
            localAllocs.[found].Buf <- None
        palLockExit ()
        0L // Win32 LocalFree returns NULL on success

// ============================================================================
// rbt-crypto / BCL Unified Crypto Primitives (AES-GCM, SHA-256, ECDSA, TLS 1.3)
// ============================================================================

#if RBT_NT

[<Literal>]
let private CryptoAesCtxBytes = 1472
let private align16 (n: int) : int = (n + 15) &&& ~~~15

let private withCryptoScratch (bytes: int) (f: int64 -> 'T) : 'T =
    let sz = max 64 bytes
    match allocRaw (int64 sz) with
    | None -> failwith "win10netcrypto: out of off-heap memory"
    | Some buf ->
        let p = addr buf
        try f p
        finally
            fillBytes buf 0L (int64 sz) 0uy |> ignore
            release buf

let private digestSize (alg: int) : int =
    match alg with
    | 1 -> 20
    | 2 -> 28
    | 3 -> 32
    | 4 -> 48
    | 5 -> 64
    | _ -> 32

let mutable private drbgSeq = 1L

let private cryptoHashBytes (alg: int) (data: byte[]) : byte[] =
    let feat = cryptoCpuFeatures ()
    let outLen = digestSize alg
    let outOff = align16 (max 1 data.Length)
    withCryptoScratch (outOff + outLen) (fun b ->
        if data.Length > 0 then copyBytesToRaw data 0 b data.Length
        let got = cryptoHash alg (b + int64 outOff) b data.Length feat
        if got <> outLen then failwith "crypto hash failed"
        copyRawToBytes (b + int64 outOff) outLen)

let private cryptoHmacBytes (alg: int) (key: byte[]) (data: byte[]) : byte[] =
    let feat = cryptoCpuFeatures ()
    let outLen = digestSize alg
    let dataOff = align16 (max 1 key.Length)
    let outOff = dataOff + align16 (max 1 data.Length)
    withCryptoScratch (outOff + outLen) (fun b ->
        if key.Length > 0 then copyBytesToRaw key 0 b key.Length
        if data.Length > 0 then copyBytesToRaw data 0 (b + int64 dataOff) data.Length
        let got = cryptoHmac alg (b + int64 outOff) b key.Length (b + int64 dataOff) data.Length feat
        if got <> outLen then failwith "crypto hmac failed"
        copyRawToBytes (b + int64 outOff) outLen)

let private cryptoRandomBytes (n: int) : byte[] =
    if n <= 0 then [||]
    else
        let feat = cryptoCpuFeatures ()
        withCryptoScratch (max 64 n + 64) (fun b ->
            let ok =
                if (feat &&& 16) <> 0 then cryptoRandFill b n 1
                elif (feat &&& 8) <> 0 then cryptoRandFill b n 0
                else 0
            if ok = 1 then copyRawToBytes b n
            else
                let out = Array.zeroCreate<byte> n
                let mutable pos = 0
                let seedPtr = b + int64 (align16 n)
                let hashPtr = seedPtr + 32L
                while pos < n do
                    drbgSeq <- drbgSeq + 1L
                    ptrWrite64 seedPtr (cpuRdtsc ())
                    ptrWrite64 (seedPtr + 8L) drbgSeq
                    ptrWrite64 (seedPtr + 16L) (int64 pos)
                    ptrWrite64 (seedPtr + 24L) 0x5242544E45544331L
                    cryptoHash 3 hashPtr seedPtr 32 feat |> ignore
                    let take = min 32 (n - pos)
                    let mutable i = 0
                    while i < take do
                        out.[pos + i] <- byte (readU8 (hashPtr + int64 i))
                        i <- i + 1
                    pos <- pos + take
                out)

let private cryptoAeadOp (decrypt: bool) (chacha: bool) (key: byte[]) (nonce: byte[]) (aad: byte[]) (src: byte[]) : byte[] option =
    if nonce.Length <> 12 then None
    elif decrypt && src.Length < 16 then None
    else
        let feat = cryptoCpuFeatures ()
        let dataLen = if decrypt then src.Length - 16 else src.Length
        let keyOff = if chacha then 0 else align16 CryptoAesCtxBytes
        let nonceOff = keyOff + align16 (max 1 key.Length)
        let aadOff = nonceOff + align16 nonce.Length
        let srcOff = aadOff + align16 (max 1 aad.Length)
        let dstOff = srcOff + align16 (max 1 dataLen)
        let tagOff = dstOff + align16 (max 1 dataLen)
        withCryptoScratch (tagOff + 16) (fun b ->
            let keyPtr = b + int64 keyOff
            let noncePtr = b + int64 nonceOff
            let aadPtr = b + int64 aadOff
            let srcPtr = b + int64 srcOff
            let dstPtr = b + int64 dstOff
            let tagPtr = b + int64 tagOff
            copyBytesToRaw key 0 keyPtr key.Length
            copyBytesToRaw nonce 0 noncePtr nonce.Length
            if aad.Length > 0 then copyBytesToRaw aad 0 aadPtr aad.Length
            if dataLen > 0 then copyBytesToRaw src 0 srcPtr dataLen
            if decrypt then copyBytesToRaw src dataLen tagPtr 16
            let ok =
                if chacha then
                    if key.Length <> 32 then 0
                    elif decrypt then cryptoChacha20Poly1305Decrypt keyPtr noncePtr aadPtr aad.Length srcPtr dstPtr dataLen tagPtr
                    else cryptoChacha20Poly1305Encrypt keyPtr noncePtr aadPtr aad.Length srcPtr dstPtr dataLen tagPtr
                else
                    let rounds = cryptoAesInit b keyPtr key.Length feat
                    if rounds <> 6 + key.Length / 4 then 0
                    elif decrypt then cryptoAesGcmDecrypt b noncePtr nonce.Length aadPtr aad.Length srcPtr dstPtr dataLen tagPtr 16 feat
                    else cryptoAesGcmEncrypt b noncePtr nonce.Length aadPtr aad.Length srcPtr dstPtr dataLen tagPtr 16 feat
            if ok <> 1 then None
            elif decrypt then
                if dataLen = 0 then Some [||] else Some (copyRawToBytes dstPtr dataLen)
            else
                let out = Array.zeroCreate<byte> (dataLen + 16)
                let mutable i = 0
                while i < dataLen do out.[i] <- byte (readU8 (dstPtr + int64 i)); i <- i + 1
                let mutable j = 0
                while j < 16 do out.[dataLen + j] <- byte (readU8 (tagPtr + int64 j)); j <- j + 1
                Some out)

let private verifyEcNative (coordLen: int) (verifyFn: int64 -> int64 -> int64 -> int -> int) (point: byte[]) (digest: byte[]) (rawSig: byte[]) : bool =
    if point.Length <> 1 + 2 * coordLen || point.[0] <> 4uy || rawSig.Length <> 2 * coordLen then false
    elif digest.Length <> 32 && digest.Length <> 48 && digest.Length <> 64 then false
    else
        let pubOff = align16 (2 * coordLen)
        let hashOff = pubOff + align16 (2 * coordLen)
        withCryptoScratch (hashOff + digest.Length) (fun b ->
            copyBytesToRaw rawSig 0 b rawSig.Length
            copyBytesToRaw point 1 (b + int64 pubOff) (2 * coordLen)
            copyBytesToRaw digest 0 (b + int64 hashOff) digest.Length
            verifyFn b (b + int64 pubOff) (b + int64 hashOff) digest.Length = 1)

let private verifyRsaNative (pss: bool) (alg: int) (modulus: byte[]) (exponent: int) (digest: byte[]) (signature: byte[]) : bool =
    if alg < 3 || alg > 5 || digest.Length <> digestSize alg
       || modulus.Length < 256 || modulus.Length > 512 || signature.Length <> modulus.Length
       || exponent < 3 || exponent % 2 = 0 then false
    else
        let feat = cryptoCpuFeatures ()
        let modOff = align16 signature.Length
        let hashOff = modOff + align16 modulus.Length
        withCryptoScratch (hashOff + digest.Length) (fun b ->
            copyBytesToRaw signature 0 b signature.Length
            copyBytesToRaw modulus 0 (b + int64 modOff) modulus.Length
            copyBytesToRaw digest 0 (b + int64 hashOff) digest.Length
            if pss then
                cryptoRsaPssVerify b signature.Length (b + int64 modOff) modulus.Length exponent (b + int64 hashOff) alg alg digest.Length feat = 1
            else
                cryptoRsaPkcs1Verify b signature.Length (b + int64 modOff) modulus.Length exponent (b + int64 hashOff) alg = 1)

let private makePrimitiveVerifier () : X509.PrimitiveVerifier =
    { Hash = cryptoHashBytes
      VerifyP256 = verifyEcNative 32 cryptoP256EcdsaVerify
      VerifyP384 = verifyEcNative 48 cryptoP384EcdsaVerify
      VerifyP521 = verifyEcNative 66 cryptoP521EcdsaVerify
      VerifyRsa = verifyRsaNative }

let private makeX25519Kex () : KexProvider =
    { GenerateKeyPair = fun () ->
          let scalar = cryptoRandomBytes 32
          let pub =
              withCryptoScratch 64 (fun b ->
                  copyBytesToRaw scalar 0 b 32
                  if cryptoX25519Base (b + 32L) b <> 1 then failwith "x25519 keygen"
                  copyRawToBytes (b + 32L) 32)
          scalar, pub
      DeriveSharedSecret = fun scalar peer ->
          if scalar.Length <> 32 || peer.Length <> 32 then AlertProtocol.fail Alert.illegalParameter
          let res =
              withCryptoScratch 96 (fun b ->
                  copyBytesToRaw scalar 0 b 32
                  copyBytesToRaw peer 0 (b + 32L) 32
                  if cryptoX25519 (b + 64L) b (b + 32L) <> 1 then None
                  else Some (copyRawToBytes (b + 64L) 32))
          match res with Some s -> s | None -> AlertProtocol.fail Alert.illegalParameter }

let private makeNistKex (coordLen: int) (checkScalar: int64 -> int) (baseMul: int64 -> int64 -> int) (pointMul: int64 -> int64 -> int64 -> int) : KexProvider =
    let pubLen = 1 + 2 * coordLen
    let validScalar (s: byte[]) =
        if s.Length <> coordLen then false
        else withCryptoScratch coordLen (fun b -> copyBytesToRaw s 0 b coordLen; checkScalar b = 1)
    { GenerateKeyPair = fun () ->
          let mutable found = None
          let mutable tries = 0
          while found.IsNone && tries < 32 do
              tries <- tries + 1
              let scalar = cryptoRandomBytes coordLen
              if validScalar scalar then
                  let pt =
                      withCryptoScratch (3 * coordLen) (fun b ->
                          copyBytesToRaw scalar 0 b coordLen
                          if baseMul (b + int64 coordLen) b <> 1 then None
                          else
                              let out = Array.zeroCreate<byte> pubLen
                              out.[0] <- 4uy
                              let mutable i = 0
                              while i < 2 * coordLen do
                                  out.[1 + i] <- byte (readU8 (b + int64 coordLen + int64 i))
                                  i <- i + 1
                              Some out)
                  match pt with Some p -> found <- Some (scalar, p) | None -> ()
          match found with Some pair -> pair | None -> failwith "ec keygen"
      DeriveSharedSecret = fun scalar peer ->
          if peer.Length <> pubLen || peer.[0] <> 4uy || not (validScalar scalar) then
              AlertProtocol.fail Alert.illegalParameter
          let res =
              withCryptoScratch (5 * coordLen) (fun b ->
                  copyBytesToRaw scalar 0 b coordLen
                  copyBytesToRaw peer 1 (b + int64 coordLen) (2 * coordLen)
                  if pointMul (b + int64 (3 * coordLen)) b (b + int64 coordLen) <> 1 then None
                  else Some (copyRawToBytes (b + int64 (3 * coordLen)) coordLen))
          match res with Some s -> s | None -> AlertProtocol.fail Alert.illegalParameter }

let private makeCryptoProvider () : CryptoProvider =
    let sha256 = { OutputLength = 32; Hash = cryptoHashBytes 3; Hmac = cryptoHmacBytes 3 }
    let sha384 = { OutputLength = 48; Hash = cryptoHashBytes 4; Hmac = cryptoHmacBytes 4 }
    let aes128 =
        { KeyLength = 16; NonceLength = 12; TagLength = 16
          Seal = fun k n a pt -> match cryptoAeadOp false false k n a pt with Some x -> x | None -> failwith "aead"
          Open = fun k n a ct -> cryptoAeadOp true false k n a ct }
    let aes256 =
        { KeyLength = 32; NonceLength = 12; TagLength = 16
          Seal = fun k n a pt -> match cryptoAeadOp false false k n a pt with Some x -> x | None -> failwith "aead"
          Open = fun k n a ct -> cryptoAeadOp true false k n a ct }
    let chacha =
        { KeyLength = 32; NonceLength = 12; TagLength = 16
          Seal = fun k n a pt -> match cryptoAeadOp false true k n a pt with Some x -> x | None -> failwith "aead"
          Open = fun k n a ct -> cryptoAeadOp true true k n a ct }
    let x25519 = makeX25519Kex ()
    let p256 = makeNistKex 32 cryptoP256ScalarCheck cryptoP256BaseMul cryptoP256Mul
    let p384 = makeNistKex 48 cryptoP384ScalarCheck cryptoP384BaseMul cryptoP384Mul
    let verifier = makePrimitiveVerifier ()
    { Random = cryptoRandomBytes
      Hash = function SHA256 -> sha256 | SHA384 -> sha384
      Aead = function
          | CipherSuite.TLS_AES_128_GCM_SHA256 | CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256 | CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256 -> aes128
          | CipherSuite.TLS_AES_256_GCM_SHA384 | CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384 | CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384 -> aes256
          | _ -> chacha
      Kex = function NamedGroup.x25519 -> x25519 | NamedGroup.secp256r1 -> p256 | _ -> p384
      VerifySignature = X509.verifyTlsSignature verifier }

let private p256PublicFromScalar (scalar: byte[]) : byte[] =
    withCryptoScratch 96 (fun b ->
        copyBytesToRaw scalar 0 b 32
        if cryptoP256BaseMul (b + 32L) b <> 1 then failwith "p256 pub"
        let out = Array.zeroCreate<byte> 65
        out.[0] <- 4uy
        let mutable i = 0
        while i < 64 do out.[1 + i] <- byte (readU8 (b + 32L + int64 i)); i <- i + 1
        out)

let private p256SignRawSha256 (scalar: byte[]) (data: byte[]) : byte[] =
    let digest = cryptoHashBytes 3 data
    let feat = cryptoCpuFeatures ()
    withCryptoScratch 128 (fun b ->
        copyBytesToRaw scalar 0 b 32
        copyBytesToRaw digest 0 (b + 32L) 32
        if cryptoP256EcdsaSign (b + 64L) b (b + 32L) 32 feat <> 1 then failwith "p256 sign"
        copyRawToBytes (b + 64L) 64)

let private preferredTlsGroups = [ NamedGroup.x25519; NamedGroup.secp256r1; NamedGroup.secp384r1 ]

#else

let private cryptoHashBytes (alg: int) (data: byte[]) : byte[] =
    match alg with
    | 1 -> SHA1.HashData(data)
    | 3 -> SHA256.HashData(data)
    | 4 -> SHA384.HashData(data)
    | 5 -> SHA512.HashData(data)
    | _ -> SHA256.HashData(data)

let private cryptoHmacBytes (alg: int) (key: byte[]) (data: byte[]) : byte[] =
    match alg with
    | 3 -> HMACSHA256.HashData(key, data)
    | 4 -> HMACSHA384.HashData(key, data)
    | _ -> HMACSHA256.HashData(key, data)

let private cryptoRandomBytes (n: int) : byte[] =
    RandomNumberGenerator.GetBytes(n)

let private cryptoAeadOp (decrypt: bool) (_chacha: bool) (key: byte[]) (nonce: byte[]) (aad: byte[]) (src: byte[]) : byte[] option =
    if nonce.Length <> 12 then None
    elif decrypt && src.Length < 16 then None
    else
        try
            use g = new AesGcm(key, 16)
            if decrypt then
                let dLen = src.Length - 16
                let pt = Array.zeroCreate<byte> dLen
                g.Decrypt(ReadOnlySpan<byte>(nonce), ReadOnlySpan<byte>(src, 0, dLen), ReadOnlySpan<byte>(src, dLen, 16), Span<byte>(pt), ReadOnlySpan<byte>(aad))
                Some pt
            else
                let ct = Array.zeroCreate<byte> src.Length
                let tag = Array.zeroCreate<byte> 16
                g.Encrypt(ReadOnlySpan<byte>(nonce), ReadOnlySpan<byte>(src), Span<byte>(ct), Span<byte>(tag), ReadOnlySpan<byte>(aad))
                Some (Array.append ct tag)
        with _ -> None

let private verifyEcBcl (curve: ECCurve) (coordLen: int) (point: byte[]) (digest: byte[]) (rawSig: byte[]) : bool =
    if point.Length <> 1 + 2 * coordLen || point.[0] <> 4uy || rawSig.Length <> 2 * coordLen then false
    else
        try
            let mutable ep = ECParameters()
            ep.Curve <- curve
            ep.Q <- ECPoint(X = Array.sub point 1 coordLen, Y = Array.sub point (1 + coordLen) coordLen)
            use ecdsa = ECDsa.Create(ep)
            ecdsa.VerifyHash(digest, rawSig, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
        with _ -> false

let private verifyRsaBcl (pss: bool) (alg: int) (modulus: byte[]) (exponent: int) (digest: byte[]) (signature: byte[]) : bool =
    try
        let hName = match alg with 3 -> HashAlgorithmName.SHA256 | 4 -> HashAlgorithmName.SHA384 | _ -> HashAlgorithmName.SHA512
        let mutable v = exponent
        let rev = ResizeArray<byte>()
        while v > 0 do rev.Add(byte (v &&& 0xFF)); v <- v >>> 8
        rev.Reverse()
        let mutable rp = RSAParameters()
        rp.Modulus <- modulus
        rp.Exponent <- rev.ToArray()
        use rsa = RSA.Create(rp)
        rsa.VerifyHash(digest, signature, hName, if pss then RSASignaturePadding.Pss else RSASignaturePadding.Pkcs1)
    with _ -> false

let private makePrimitiveVerifier () : X509.PrimitiveVerifier =
    { Hash = cryptoHashBytes
      VerifyP256 = verifyEcBcl ECCurve.NamedCurves.nistP256 32
      VerifyP384 = verifyEcBcl ECCurve.NamedCurves.nistP384 48
      VerifyP521 = verifyEcBcl ECCurve.NamedCurves.nistP521 66
      VerifyRsa = verifyRsaBcl }

let private makeBclEcdhKex (curve: ECCurve) (coordLen: int) : KexProvider =
    { GenerateKeyPair = fun () ->
          use dh = ECDiffieHellman.Create(curve)
          let p = dh.ExportParameters(true)
          let pub = Array.concat [ [| 4uy |]; p.Q.X; p.Q.Y ]
          p.D, pub
      DeriveSharedSecret = fun scalar peer ->
          if peer.Length <> 1 + 2 * coordLen || peer.[0] <> 4uy then AlertProtocol.fail Alert.illegalParameter
          let mutable myP = ECParameters()
          myP.Curve <- curve
          myP.D <- scalar
          use dh = ECDiffieHellman.Create(myP)
          let mutable peerP = ECParameters()
          peerP.Curve <- curve
          peerP.Q <- ECPoint(X = Array.sub peer 1 coordLen, Y = Array.sub peer (1 + coordLen) coordLen)
          use peerDh = ECDiffieHellman.Create(peerP)
          dh.DeriveRawSecretAgreement(peerDh.PublicKey) }

let private makeCryptoProvider () : CryptoProvider =
    let sha256 = { OutputLength = 32; Hash = cryptoHashBytes 3; Hmac = cryptoHmacBytes 3 }
    let sha384 = { OutputLength = 48; Hash = cryptoHashBytes 4; Hmac = cryptoHmacBytes 4 }
    let mkAes kLen =
        { KeyLength = kLen; NonceLength = 12; TagLength = 16
          Seal = fun k n a pt -> match cryptoAeadOp false false k n a pt with Some x -> x | None -> failwith "aead"
          Open = fun k n a ct -> cryptoAeadOp true false k n a ct
          CreateCipher = fun key ->
              let g = new AesGcm(key, 16)
              { new IAeadCipher with
                  member _.Seal(n, a, pt, ct, tag) = g.Encrypt(n, pt, ct, tag, a)
                  member _.Open(n, a, ct, tag, pt) = try g.Decrypt(n, ct, tag, pt, a); true with _ -> false
                  member _.Dispose() = g.Dispose() } }
    let p256 = makeBclEcdhKex ECCurve.NamedCurves.nistP256 32
    let p384 = makeBclEcdhKex ECCurve.NamedCurves.nistP384 48
    let verifier = makePrimitiveVerifier ()
    { Random = cryptoRandomBytes
      Hash = function SHA256 -> sha256 | SHA384 -> sha384
      Aead = function
          | CipherSuite.TLS_AES_256_GCM_SHA384 | CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384 -> mkAes 32
          | _ -> mkAes 16
      Kex = function NamedGroup.secp384r1 -> p384 | _ -> p256
      VerifySignature = X509.verifyTlsSignature verifier }

let private p256PublicFromScalar (scalar: byte[]) : byte[] =
    let mutable ep = ECParameters()
    ep.Curve <- ECCurve.NamedCurves.nistP256
    ep.D <- scalar
    use ecdsa = ECDsa.Create(ep)
    let pub = ecdsa.ExportParameters(false)
    Array.concat [ [| 4uy |]; pub.Q.X; pub.Q.Y ]

let private p256SignRawSha256 (scalar: byte[]) (data: byte[]) : byte[] =
    let mutable ep = ECParameters()
    ep.Curve <- ECCurve.NamedCurves.nistP256
    ep.D <- scalar
    use ecdsa = ECDsa.Create(ep)
    ecdsa.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)

let private preferredTlsGroups = [ NamedGroup.secp256r1; NamedGroup.secp384r1 ]

#endif

// ============================================================================
// Pure-F# X.509 v3 P-256 DER Builder (for loopback TLS & PKI verification)
// ============================================================================

let private derLen (n: int) : byte[] =
    if n < 0x80 then [| byte n |]
    elif n < 0x100 then [| 0x81uy; byte n |]
    else [| 0x82uy; byte (n >>> 8); byte (n &&& 0xFF) |]

let private derTlv (tag: byte) (content: byte[]) : byte[] =
    Array.concat [ [| tag |]; derLen content.Length; content ]

let private derSeq (parts: byte[] list) : byte[] = derTlv 0x30uy (Array.concat parts)
let private derSet (parts: byte[] list) : byte[] = derTlv 0x31uy (Array.concat parts)

let private derInt (raw: byte[]) : byte[] =
    let mutable i = 0
    while i < raw.Length - 1 && raw.[i] = 0uy do i <- i + 1
    let trimmed = Array.sub raw i (raw.Length - i)
    let body = if (trimmed.[0] &&& 0x80uy) <> 0uy then Array.append [| 0uy |] trimmed else trimmed
    derTlv 0x02uy body

let private derBitString (bits: byte[]) : byte[] = derTlv 0x03uy (Array.append [| 0uy |] bits)
let private derOctetString (bytes: byte[]) : byte[] = derTlv 0x04uy bytes
let private derOid (encoded: byte[]) : byte[] = derTlv 0x06uy encoded
let private derUtf8 (s: string) : byte[] = derTlv 0x0Cuy (Array.init s.Length (fun i -> byte s.[i]))
let private derUtcTime (s: string) : byte[] = derTlv 0x17uy (Array.init s.Length (fun i -> byte s.[i]))

let private encodeEcdsaSigDer (raw64: byte[]) : byte[] =
    derSeq [ derInt (Array.sub raw64 0 32); derInt (Array.sub raw64 32 32) ]

let private oidEcdsaWithSha256  = [| 0x2Auy; 0x86uy; 0x48uy; 0xCEuy; 0x3Duy; 0x04uy; 0x03uy; 0x02uy |]
let private oidEcPublicKey      = [| 0x2Auy; 0x86uy; 0x48uy; 0xCEuy; 0x3Duy; 0x02uy; 0x01uy |]
let private oidPrime256v1       = [| 0x2Auy; 0x86uy; 0x48uy; 0xCEuy; 0x3Duy; 0x03uy; 0x01uy; 0x07uy |]
let private oidCommonName       = [| 0x55uy; 0x04uy; 0x03uy |]
let private oidKeyUsage         = [| 0x55uy; 0x1Duy; 0x0Fuy |]
let private oidBasicConstraints = [| 0x55uy; 0x1Duy; 0x13uy |]
let private oidSan              = [| 0x55uy; 0x1Duy; 0x11uy |]
let private oidExtKeyUsage      = [| 0x55uy; 0x1Duy; 0x25uy |]
let private oidServerAuthBytes  = [| 0x2Buy; 0x06uy; 0x01uy; 0x05uy; 0x05uy; 0x07uy; 0x03uy; 0x01uy |]

let private makeDn (cn: string) : byte[] =
    derSeq [ derSet [ derSeq [ derOid oidCommonName; derUtf8 cn ] ] ]

let private makeExt (oid: byte[]) (critical: bool) (value: byte[]) : byte[] =
    if critical then derSeq [ derOid oid; derTlv 0x01uy [| 0xFFuy |]; derOctetString value ]
    else derSeq [ derOid oid; derOctetString value ]

let private makeDeterministicScalar (seed: byte) : byte[] =
    let s = Array.zeroCreate<byte> 32
    let mutable i = 0
    while i < 32 do
        s.[i] <- byte (((int seed * 37 + i * 13 + 7) &&& 0x7F) ||| 1)
        i <- i + 1
    s.[0] <- 0x11uy
    s

let buildP256TestCert (serialByte: byte) (subjectCn: string) (issuerCn: string)
                      (subjectScalar: byte[]) (issuerScalar: byte[])
                      (isCa: bool) (dnsSan: string option) : byte[] =
    let pubPoint = p256PublicFromScalar subjectScalar
    let sigAlgId = derSeq [ derOid oidEcdsaWithSha256 ]
    let spki = derSeq [ derSeq [ derOid oidEcPublicKey; derOid oidPrime256v1 ]; derBitString pubPoint ]
    let validity = derSeq [ derUtcTime "240101000000Z"; derUtcTime "351231235959Z" ]
    let exts =
        if isCa then
            [ makeExt oidBasicConstraints true (derSeq [ derTlv 0x01uy [| 0xFFuy |] ])
              makeExt oidKeyUsage true (derTlv 0x03uy [| 0x02uy; 0x04uy |]) ]
        else
            let sanExt =
                match dnsSan with
                | Some host ->
                    let gn = derTlv 0x82uy (Array.init host.Length (fun i -> byte host.[i]))
                    [ makeExt oidSan false (derSeq [ gn ]) ]
                | None -> []
            [ makeExt oidBasicConstraints true (derSeq [])
              makeExt oidKeyUsage true (derTlv 0x03uy [| 0x00uy; 0x80uy |])
              makeExt oidExtKeyUsage false (derSeq [ derOid oidServerAuthBytes ]) ] @ sanExt
    let tbs =
        derSeq
            [ derTlv 0xA0uy (derInt [| 2uy |])
              derInt [| serialByte |]
              sigAlgId
              makeDn issuerCn
              validity
              makeDn subjectCn
              spki
              derTlv 0xA3uy (derSeq exts) ]
    let signature = encodeEcdsaSigDer (p256SignRawSha256 issuerScalar tbs)
    derSeq [ tbs; sigAlgId; derBitString signature ]

// ============================================================================
// Capability State: NtTrust Root Store, DPAPI Domain Key & Net/1 Grants
// ============================================================================

let mutable private clockSec = DefaultClockSec
let mutable private trustRootDers : byte[][] = [||]
let mutable private activeTrustGrant : NtTrust.Grant option = None
let mutable private dpapiDomainId = 1L
let mutable private netCapMask = NetCapNone
let mutable private netCapDenials = 0L

let getNetCapDenials () : int64 = netCapDenials
let getNetCapMask () : int64 = netCapMask

let grantNetCapability (mask: int64) : unit =
    palLockEnter ()
    netCapMask <- netCapMask ||| mask
    palLockExit ()

let setNetCapability (mask: int64) : unit =
    palLockEnter ()
    netCapMask <- mask
    palLockExit ()

let revokeNetCapability () : unit =
    palLockEnter ()
    netCapMask <- NetCapNone
    palLockExit ()

let setCryptoClockSec (unixSec: int64) : unit =
    clockSec <- if unixSec > 0L then unixSec else DefaultClockSec

let setDpapiCapabilityDomain (domainId: int64) : unit =
    dpapiDomainId <- domainId

let private rebuildTrustGrant () : bool =
    if trustRootDers.Length = 0 then
        match activeTrustGrant with Some g -> NtTrust.revoke g | None -> ()
        activeTrustGrant <- None
        true
    else
        match NtTrust.create (makePrimitiveVerifier ()) (fun () -> clockSec) trustRootDers with
        | Some g ->
            match activeTrustGrant with Some old -> NtTrust.revoke old | None -> ()
            activeTrustGrant <- Some g
            true
        | None -> false

let grantTrustRootDer (der: byte[]) : bool =
    let next = Array.append trustRootDers [| der |]
    match NtTrust.create (makePrimitiveVerifier ()) (fun () -> clockSec) next with
    | Some g ->
        match activeTrustGrant with Some old -> NtTrust.revoke old | None -> ()
        trustRootDers <- next
        activeTrustGrant <- Some g
        true
    | None -> false

let clearTrustRoots () : unit =
    match activeTrustGrant with Some g -> NtTrust.revoke g | None -> ()
    activeTrustGrant <- None
    trustRootDers <- [||]

/// Extract Common Name (OID 2.5.4.3) string from a DER-encoded Name slice.
let private extractCnFromDerName (raw: byte[]) : string =
    // Search for OID 55 04 03 inside DER Name sequence
    let mutable found = ""
    let mutable i = 0
    while i + 6 < raw.Length && found.Length = 0 do
        if raw.[i] = 0x06uy && raw.[i + 1] = 0x03uy &&
           raw.[i + 2] = 0x55uy && raw.[i + 3] = 0x04uy && raw.[i + 4] = 0x03uy then
            let valTagIdx = i + 5
            if valTagIdx + 1 < raw.Length then
                let len = int raw.[valTagIdx + 1]
                if len > 0 && len < 128 && valTagIdx + 2 + len <= raw.Length then
                    let cs = Array.init len (fun k -> char raw.[valTagIdx + 2 + k])
                    found <- String(cs)
        i <- i + 1
    found

// ============================================================================
// PART 1: `crypt32.dll` (X.509 Cert Store, Chain Verification via NtTrust, DPAPI)
// ============================================================================

[<NoEquality; NoComparison>]
type private CertCtxEntry = {
    mutable Active: bool
    mutable RefCount: int
    mutable CtxAddr: int64
    mutable Buf: BufRef option
    mutable Der: byte[]
    mutable Sha1: byte[]
    mutable SubjectCn: string
    mutable IssuerCn: string
    mutable StoreId: int
}

[<NoEquality; NoComparison>]
type private CertStoreEntry = {
    mutable Active: bool
    mutable IsSystemRoot: bool
    mutable Name: string
    mutable CertIds: int[]
    mutable CertCount: int
}

[<NoEquality; NoComparison>]
type private ChainCtxEntry = {
    mutable Active: bool
    mutable CtxAddr: int64
    mutable Buf: BufRef option
    mutable ErrorStatus: int
    mutable ChainDers: byte[][]
}

let private mkEmptyCertCtx () : CertCtxEntry =
    { Active = false; RefCount = 0; CtxAddr = 0L; Buf = None; Der = [||]; Sha1 = [||]; SubjectCn = ""; IssuerCn = ""; StoreId = -1 }

let private mkEmptyCertStore () : CertStoreEntry =
    { Active = false; IsSystemRoot = false; Name = ""; CertIds = [||]; CertCount = 0 }

let private mkEmptyChainCtx () : ChainCtxEntry =
    { Active = false; CtxAddr = 0L; Buf = None; ErrorStatus = 0; ChainDers = [||] }

let mutable private certCtxs : CertCtxEntry[] = Array.init 64 (fun _ -> mkEmptyCertCtx ())
let mutable private certCtxCount = 0

let mutable private certStores : CertStoreEntry[] = Array.init 16 (fun _ -> mkEmptyCertStore ())
let mutable private certStoreCount = 0

let mutable private chainCtxs : ChainCtxEntry[] = Array.init 32 (fun _ -> mkEmptyChainCtx ())
let mutable private chainCtxCount = 0

[<Literal>]
let private StoreHandleTag = 0x53544F5200000000L

let private encodeStoreHandle (id: int) : int64 = StoreHandleTag ||| int64 (id + 1)
let private decodeStoreHandle (h: int64) : int =
    if (h &&& 0xFFFFFFFF00000000L) <> StoreHandleTag then -1
    else
        let id = int (h &&& 0xFFFFFFFFL) - 1
        if id >= 0 && id < certStoreCount && certStores.[id].Active then id else -1

let private allocCertCtxLocked () : int =
    let mutable i = 0
    let mutable found = -1
    while i < certCtxCount && found < 0 do
        if not certCtxs.[i].Active then found <- i
        i <- i + 1
    if found >= 0 then found
    else
        if certCtxCount = certCtxs.Length then
            let old = certCtxs.Length
            certCtxs <- Array.init (old * 2) (fun idx -> if idx < old then certCtxs.[idx] else mkEmptyCertCtx ())
        let idx = certCtxCount
        certCtxCount <- certCtxCount + 1
        idx

let private allocCertStoreLocked () : int =
    let mutable i = 0
    let mutable found = -1
    while i < certStoreCount && found < 0 do
        if not certStores.[i].Active then found <- i
        i <- i + 1
    if found >= 0 then found
    else
        if certStoreCount = certStores.Length then
            let old = certStores.Length
            certStores <- Array.init (old * 2) (fun idx -> if idx < old then certStores.[idx] else mkEmptyCertStore ())
        let idx = certStoreCount
        certStoreCount <- certStoreCount + 1
        idx

let private allocChainCtxLocked () : int =
    let mutable i = 0
    let mutable found = -1
    while i < chainCtxCount && found < 0 do
        if not chainCtxs.[i].Active then found <- i
        i <- i + 1
    if found >= 0 then found
    else
        if chainCtxCount = chainCtxs.Length then
            let old = chainCtxs.Length
            chainCtxs <- Array.init (old * 2) (fun idx -> if idx < old then chainCtxs.[idx] else mkEmptyChainCtx ())
        let idx = chainCtxCount
        chainCtxCount <- chainCtxCount + 1
        idx

let private findCertCtxByAddrLocked (pCtx: int64) : int =
    if pCtx = 0L then -1
    else
        let mutable i = 0
        let mutable found = -1
        while i < certCtxCount && found < 0 do
            if certCtxs.[i].Active && certCtxs.[i].CtxAddr = pCtx then found <- i
            i <- i + 1
        found

let private createCertCtxFromDer (der: byte[]) (storeId: int) : int * int64 =
    match X509.parseCertificate der with
    | Error _ -> (-1, 0L)
    | Ok parsed ->
        let subCn = extractCnFromDerName (Der.toBytes parsed.SubjectRaw)
        let issCn = extractCnFromDerName (Der.toBytes parsed.IssuerRaw)
        let sha1 = cryptoHashBytes 1 der
        // Allocate CERT_CONTEXT (40B) + CERT_INFO (208B) + DER bytes in ONE off-heap EnvBuf!
        let total = 40 + 208 + der.Length
        match allocRaw (int64 total) with
        | None -> (-1, 0L)
        | Some b ->
            let p = addr b
            let infoPtr = p + 40L
            let derPtr = p + 248L
            copyBytesToRaw der 0 derPtr der.Length
            // CERT_CONTEXT: +0 dwCertEncodingType, +8 pbCertEncoded, +16 cbCertEncoded, +24 pCertInfo, +32 hCertStore
            ptrWrite32 (p + 0L) (int X509AsnEncoding)
            ptrWrite64 (p + 8L) derPtr
            ptrWrite32 (p + 16L) der.Length
            ptrWrite64 (p + 24L) infoPtr
            ptrWrite64 (p + 32L) (if storeId >= 0 then encodeStoreHandle storeId else 0L)
            // CERT_INFO: +0 dwVersion = 2 (v3)
            ptrWrite32 (infoPtr + 0L) 2
            palLockEnter ()
            let id = allocCertCtxLocked ()
            let c = certCtxs.[id]
            c.Active <- true
            c.RefCount <- 1
            c.CtxAddr <- p
            c.Buf <- Some b
            c.Der <- der
            c.Sha1 <- sha1
            c.SubjectCn <- subCn
            c.IssuerCn <- issCn
            c.StoreId <- storeId
            palLockExit ()
            (id, p)

let private decCertCtxLocked (id: int) : unit =
    if id >= 0 && id < certCtxCount && certCtxs.[id].Active then
        let c = certCtxs.[id]
        c.RefCount <- c.RefCount - 1
        if c.RefCount <= 0 then
            match c.Buf with Some b -> release b | None -> ()
            certCtxs.[id] <- mkEmptyCertCtx ()

let private addCertIdToStoreLocked (sid: int) (cid: int) : unit =
    let st = certStores.[sid]
    if st.CertCount = st.CertIds.Length then
        let next = Array.zeroCreate<int> (max 8 (st.CertIds.Length * 2))
        let mutable i = 0
        while i < st.CertCount do next.[i] <- st.CertIds.[i]; i <- i + 1
        st.CertIds <- next
    st.CertIds.[st.CertCount] <- cid
    st.CertCount <- st.CertCount + 1

let certCreateCertificateContext (dwCertEncodingType: int64) (pbCertEncoded: int64) (cbCertEncoded: int64) : int64 =
    let len = int cbCertEncoded
    if (dwCertEncodingType &&& X509AsnEncoding) = 0L || pbCertEncoded = 0L || len <= 0 || len > 65536 then
        setLastError ErrorInvalidParameter
        0L
    else
        let der = copyRawToBytes pbCertEncoded len
        let _, p = createCertCtxFromDer der -1
        if p = 0L then setLastError ErrorInvalidData
        p

let certDuplicateCertificateContext (pCertContext: int64) : int64 =
    if pCertContext = 0L then 0L
    else
        palLockEnter ()
        let id = findCertCtxByAddrLocked pCertContext
        if id >= 0 then certCtxs.[id].RefCount <- certCtxs.[id].RefCount + 1
        palLockExit ()
        if id >= 0 then pCertContext else 0L

let certFreeCertificateContext (pCertContext: int64) : int64 =
    if pCertContext = 0L then 1L
    else
        palLockEnter ()
        let id = findCertCtxByAddrLocked pCertContext
        if id >= 0 then decCertCtxLocked id
        palLockExit ()
        1L

let certOpenStore (lpszStoreProvider: int64) (_dwEncodingType: int64) (_hCryptProv: int64) (_dwFlags: int64) (pvPara: int64) : int64 =
    if lpszStoreProvider = CertStoreProvMemory then
        palLockEnter ()
        let sid = allocCertStoreLocked ()
        let st = certStores.[sid]
        st.Active <- true
        st.IsSystemRoot <- false
        st.Name <- "MEMORY"
        st.CertIds <- Array.zeroCreate<int> 8
        st.CertCount <- 0
        palLockExit ()
        encodeStoreHandle sid
    elif lpszStoreProvider = CertStoreProvSystemW then
        let name = if pvPara <> 0L then readWideString pvPara 128 else "ROOT"
        let isRoot = strEqIgnoreCase name "ROOT"
        palLockEnter ()
        let sid = allocCertStoreLocked ()
        let st = certStores.[sid]
        st.Active <- true
        st.IsSystemRoot <- isRoot
        st.Name <- name
        st.CertIds <- Array.zeroCreate<int> 8
        st.CertCount <- 0
        palLockExit ()
        // Populate ROOT store ONLY from explicitly granted NtTrust roots (ZERO ambient OS roots!)
        if isRoot then
            let mutable i = 0
            while i < trustRootDers.Length do
                let cid, _ = createCertCtxFromDer trustRootDers.[i] sid
                if cid >= 0 then
                    palLockEnter ()
                    addCertIdToStoreLocked sid cid
                    palLockExit ()
                i <- i + 1
        encodeStoreHandle sid
    else
        setLastError ErrorNotSupported
        0L

let certOpenSystemStoreW (_hProv: int64) (szSubsystemProtocol: int64) : int64 =
    if szSubsystemProtocol = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        certOpenStore CertStoreProvSystemW X509AsnEncoding 0L 0L szSubsystemProtocol

let certCloseStore (hCertStore: int64) (_dwFlags: int64) : int64 =
    palLockEnter ()
    let sid = decodeStoreHandle hCertStore
    if sid >= 0 then
        let st = certStores.[sid]
        let mutable i = 0
        while i < st.CertCount do
            decCertCtxLocked st.CertIds.[i]
            i <- i + 1
        certStores.[sid] <- mkEmptyCertStore ()
    palLockExit ()
    if sid >= 0 then 1L
    else
        setLastError ErrorInvalidHandle
        0L

let certAddCertificateContextToStore
    (hCertStore: int64)
    (pCertContext: int64)
    (dwAddDisposition: int64)
    (ppStoreContext: int64) : int64 =
    palLockEnter ()
    let sid = decodeStoreHandle hCertStore
    let srcId = findCertCtxByAddrLocked pCertContext
    let srcDer = if sid >= 0 && srcId >= 0 then Some certCtxs.[srcId].Der else None
    palLockExit ()
    match srcDer with
    | None ->
        setLastError ErrorInvalidHandle
        0L
    | Some der ->
        // Check duplicate by DER bytes
        let mutable dupCid = -1
        palLockEnter ()
        let st = certStores.[sid]
        let mutable i = 0
        while i < st.CertCount && dupCid < 0 do
            let cid = st.CertIds.[i]
            if cid >= 0 && certCtxs.[cid].Active && certCtxs.[cid].Der = der then dupCid <- cid
            i <- i + 1
        if dupCid >= 0 && dwAddDisposition = CertStoreAddNew then
            palLockExit ()
            setLastError ErrorAlreadyExists
            0L
        elif dupCid >= 0 && dwAddDisposition = CertStoreAddUseExisting then
            let pOut = certCtxs.[dupCid].CtxAddr
            if ppStoreContext <> 0L then
                certCtxs.[dupCid].RefCount <- certCtxs.[dupCid].RefCount + 1
                ptrWrite64 ppStoreContext pOut
            palLockExit ()
            1L
        else
            palLockExit ()
            let newCid, newPtr = createCertCtxFromDer der sid
            if newCid < 0 then
                setLastError ErrorNotEnoughMemory
                0L
            else
                palLockEnter ()
                addCertIdToStoreLocked sid newCid
                if ppStoreContext <> 0L then
                    certCtxs.[newCid].RefCount <- certCtxs.[newCid].RefCount + 1
                    ptrWrite64 ppStoreContext newPtr
                palLockExit ()
                1L

let certEnumCertificatesInStore (hCertStore: int64) (pPrevCertContext: int64) : int64 =
    palLockEnter ()
    let sid = decodeStoreHandle hCertStore
    if sid < 0 then
        palLockExit ()
        setLastError ErrorInvalidHandle
        0L
    else
        let st = certStores.[sid]
        let mutable startIdx = 0
        if pPrevCertContext <> 0L then
            let prevId = findCertCtxByAddrLocked pPrevCertContext
            let mutable i = 0
            let mutable found = false
            while i < st.CertCount && not found do
                if st.CertIds.[i] = prevId then
                    startIdx <- i + 1
                    found <- true
                i <- i + 1
            if prevId >= 0 then decCertCtxLocked prevId
        let mutable res = 0L
        if startIdx < st.CertCount then
            let nextCid = st.CertIds.[startIdx]
            if nextCid >= 0 && certCtxs.[nextCid].Active then
                certCtxs.[nextCid].RefCount <- certCtxs.[nextCid].RefCount + 1
                res <- certCtxs.[nextCid].CtxAddr
        palLockExit ()
        if res = 0L then setLastError CryptENotFound
        res

let private bytesEqual (a: byte[]) (b: byte[]) : bool =
    if a.Length <> b.Length then false
    else
        let mutable i = 0
        let mutable eq = true
        while i < a.Length && eq do
            if a.[i] <> b.[i] then eq <- false
            i <- i + 1
        eq

let certFindCertificateInStore
    (hCertStore: int64)
    (_dwEncodingType: int64)
    (_dwFindFlags: int64)
    (dwFindType: int64)
    (pvFindPara: int64)
    (pPrevCertContext: int64) : int64 =
    palLockEnter ()
    let sid = decodeStoreHandle hCertStore
    if sid < 0 then
        palLockExit ()
        setLastError ErrorInvalidHandle
        0L
    else
        let st = certStores.[sid]
        let mutable startIdx = 0
        if pPrevCertContext <> 0L then
            let prevId = findCertCtxByAddrLocked pPrevCertContext
            let mutable i = 0
            let mutable found = false
            while i < st.CertCount && not found do
                if st.CertIds.[i] = prevId then
                    startIdx <- i + 1
                    found <- true
                i <- i + 1
            if prevId >= 0 then decCertCtxLocked prevId

        let targetSub =
            if dwFindType = CertFindSubjectStrW && pvFindPara <> 0L then readWideString pvFindPara 256
            else ""
        let targetHash =
            if dwFindType = CertFindSha1Hash && pvFindPara <> 0L then
                let cb = ptrRead32 (pvFindPara + 0L)
                let pb = ptrRead64 (pvFindPara + 8L)
                copyRawToBytes pb (min cb 64)
            else [||]
        let targetExistingId =
            if dwFindType = CertFindExisting && pvFindPara <> 0L then findCertCtxByAddrLocked pvFindPara
            else -1

        let mutable res = 0L
        let mutable i = startIdx
        while i < st.CertCount && res = 0L do
            let cid = st.CertIds.[i]
            if cid >= 0 && certCtxs.[cid].Active then
                let c = certCtxs.[cid]
                let matched =
                    if dwFindType = CertFindAny then true
                    elif dwFindType = CertFindSubjectStrW then
                        strContainsIgnoreCase c.SubjectCn targetSub
                    elif dwFindType = CertFindSha1Hash then
                        bytesEqual c.Sha1 targetHash
                    elif dwFindType = CertFindExisting && targetExistingId >= 0 then
                        bytesEqual c.Der certCtxs.[targetExistingId].Der
                    else false
                if matched then
                    c.RefCount <- c.RefCount + 1
                    res <- c.CtxAddr
            i <- i + 1
        palLockExit ()
        if res = 0L then setLastError CryptENotFound
        res

let certGetNameStringW
    (pCertContext: int64)
    (_dwType: int64)
    (dwFlags: int64)
    (_pvTypePara: int64)
    (pszNameString: int64)
    (cchNameString: int64) : int64 =
    palLockEnter ()
    let id = findCertCtxByAddrLocked pCertContext
    let name =
        if id >= 0 then
            if (dwFlags &&& CertNameIssuerFlag) <> 0L then certCtxs.[id].IssuerCn
            else certCtxs.[id].SubjectCn
        else ""
    palLockExit ()
    if id < 0 then 0L
    else
        let needed = name.Length + 1
        if pszNameString = 0L || int cchNameString < needed then int64 needed
        else
            let written = writeWideStr pszNameString (int cchNameString) name
            int64 (written + 1)

/// `CertGetCertificateChain`: Real X.509 cryptographic chain verification via `NtTrust` + `rbt-crypto`!
/// Strictly fail-closed when root is not in granted `NtTrust` store!
let certGetCertificateChain
    (_hChainEngine: int64)
    (pCertContext: int64)
    (_pTime: int64)
    (hAdditionalStore: int64)
    (_pChainPara: int64)
    (_dwFlags: int64)
    (_pvReserved: int64)
    (ppChainContext: int64) : int64 =
    if pCertContext = 0L || ppChainContext = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        palLockEnter ()
        let leafId = findCertCtxByAddrLocked pCertContext
        let leafDerOpt = if leafId >= 0 then Some certCtxs.[leafId].Der else None
        let extras = ResizeArray<byte[]>()
        if hAdditionalStore <> 0L then
            let sid = decodeStoreHandle hAdditionalStore
            if sid >= 0 then
                let st = certStores.[sid]
                let mutable i = 0
                while i < st.CertCount do
                    let cid = st.CertIds.[i]
                    if cid >= 0 && certCtxs.[cid].Active && cid <> leafId then
                        extras.Add(certCtxs.[cid].Der)
                    i <- i + 1
        palLockExit ()
        match leafDerOpt with
        | None ->
            setLastError ErrorInvalidHandle
            0L
        | Some leafDer ->
            let chainList = leafDer :: (List.ofArray (extras.ToArray()))
            let errStatus =
                match activeTrustGrant with
                | None -> CertTrustIsUntrustedRoot
                | Some grant ->
                    if NtTrust.verify grant None chainList then CertTrustNoError
                    else
                        // Distinguish expired vs untrusted root for accurate diagnostics
                        match X509.parseCertificate leafDer with
                        | Ok c when clockSec < c.NotBeforeUnixSec || clockSec > c.NotAfterUnixSec ->
                            CertTrustIsNotTimeValid ||| CertTrustIsUntrustedRoot
                        | _ -> CertTrustIsUntrustedRoot
            // Allocate CERT_CHAIN_CONTEXT (64 bytes) off-heap via EnvBuf
            match allocRaw 64L with
            | None ->
                setLastError ErrorNotEnoughMemory
                0L
            | Some b ->
                let p = addr b
                // CERT_CHAIN_CONTEXT: +0 cbSize(4), +4 TrustStatus.dwErrorStatus(4), +8 dwInfoStatus(4), +12 cChain(4), +16 rgpChain(8)
                ptrWrite32 (p + 0L) 64
                ptrWrite32 (p + 4L) errStatus
                ptrWrite32 (p + 8L) 0
                ptrWrite32 (p + 12L) 1
                ptrWrite64 (p + 16L) 0L
                palLockEnter ()
                let cid = allocChainCtxLocked ()
                chainCtxs.[cid].Active <- true
                chainCtxs.[cid].CtxAddr <- p
                chainCtxs.[cid].Buf <- Some b
                chainCtxs.[cid].ErrorStatus <- errStatus
                chainCtxs.[cid].ChainDers <- Array.ofList chainList
                palLockExit ()
                ptrWrite64 ppChainContext p
                1L

let certVerifyCertificateChainPolicy
    (pszPolicyOID: int64)
    (pChainContext: int64)
    (pPolicyPara: int64)
    (pPolicyStatus: int64) : int64 =
    if pChainContext = 0L || pPolicyStatus = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        palLockEnter ()
        let mutable found = -1
        let mutable i = 0
        while i < chainCtxCount && found < 0 do
            if chainCtxs.[i].Active && chainCtxs.[i].CtxAddr = pChainContext then found <- i
            i <- i + 1
        let errSt, ders =
            if found >= 0 then (chainCtxs.[found].ErrorStatus, chainCtxs.[found].ChainDers)
            else (-1, [||])
        palLockExit ()
        if found < 0 then
            setLastError ErrorInvalidHandle
            0L
        else
            let mutable policyErr = 0
            if errSt <> CertTrustNoError then
                if (errSt &&& CertTrustIsNotTimeValid) <> 0 then policyErr <- CertEExpired
                else policyErr <- CertEUntrustedRoot
            elif pszPolicyOID = CertChainPolicySsl && pPolicyPara <> 0L then
                let extra = ptrRead64 (pPolicyPara + 8L)
                if extra <> 0L then
                    let hostPtr = ptrRead64 (extra + 16L)
                    if hostPtr <> 0L then
                        let host = readWideString hostPtr 256
                        if host.Length > 0 then
                            match activeTrustGrant with
                            | Some grant ->
                                if not (NtTrust.verify grant (Some host) (List.ofArray ders)) then
                                    policyErr <- CertECnNoMatch
                            | None ->
                                policyErr <- CertEUntrustedRoot
            // CERT_CHAIN_POLICY_STATUS: +0 cbSize(4), +4 dwError(4), +8 lChainIndex(4), +12 lElementIndex(4)
            ptrWrite32 (pPolicyStatus + 4L) policyErr
            ptrWrite32 (pPolicyStatus + 8L) (if policyErr = 0 then -1 else 0)
            ptrWrite32 (pPolicyStatus + 12L) (if policyErr = 0 then -1 else 0)
            1L

let certFreeCertificateChain (pChainContext: int64) : unit =
    if pChainContext <> 0L then
        palLockEnter ()
        let mutable i = 0
        while i < chainCtxCount do
            if chainCtxs.[i].Active && chainCtxs.[i].CtxAddr = pChainContext then
                match chainCtxs.[i].Buf with Some b -> release b | None -> ()
                chainCtxs.[i] <- mkEmptyChainCtx ()
            i <- i + 1
        palLockExit ()

/// Derive a 256-bit per-capability-domain DPAPI AES-GCM key using SHA-256.
let private deriveDpapiKey (entropy: byte[]) : byte[] =
    let domBytes =
        [| byte (dpapiDomainId &&& 0xFFL)
           byte ((dpapiDomainId >>> 8) &&& 0xFFL)
           byte ((dpapiDomainId >>> 16) &&& 0xFFL)
           byte ((dpapiDomainId >>> 24) &&& 0xFFL)
           byte ((dpapiDomainId >>> 32) &&& 0xFFL)
           byte ((dpapiDomainId >>> 40) &&& 0xFFL)
           byte ((dpapiDomainId >>> 48) &&& 0xFFL)
           byte ((dpapiDomainId >>> 56) &&& 0xFFL) |]
    let prefix = Array.init 12 (fun i -> byte ("RBT-DPAPI-v1".[i]))
    cryptoHashBytes 3 (Array.concat [ prefix; domBytes; entropy ])

/// `CryptProtectData`: DPAPI AES-256-GCM encryption bound to current capability domain!
/// Output blob wire format: [4B magic "DPV1"][12B nonce][2B descrLen][descrUtf8][ct || 16B tag]
let cryptProtectData
    (pDataIn: int64)
    (szDataDescr: int64)
    (pOptionalEntropy: int64)
    (_pvReserved: int64)
    (_pPromptStruct: int64)
    (_dwFlags: int64)
    (pDataOut: int64) : int64 =
    if pDataIn = 0L || pDataOut = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let inLen = ptrRead32 (pDataIn + 0L)
        let inPtr = ptrRead64 (pDataIn + 8L)
        if inLen < 0 || (inLen > 0 && inPtr = 0L) then
            setLastError ErrorInvalidParameter
            0L
        else
            let pt = copyRawToBytes inPtr inLen
            let entropy =
                if pOptionalEntropy <> 0L then
                    let el = ptrRead32 (pOptionalEntropy + 0L)
                    let ep = ptrRead64 (pOptionalEntropy + 8L)
                    if el > 0 && ep <> 0L then copyRawToBytes ep el else [||]
                else [||]
            let descr = if szDataDescr <> 0L then readWideString szDataDescr 256 else ""
            let descrBytes = Array.init descr.Length (fun i -> byte (int descr.[i] &&& 0xFF))
            let key = deriveDpapiKey entropy
            let nonce = cryptoRandomBytes 12
            let aad = Array.concat [ [| 0x44uy; 0x50uy; 0x56uy; 0x31uy |]; descrBytes ]
            match cryptoAeadOp false false key nonce aad pt with
            | None ->
                setLastError ErrorInvalidData
                0L
            | Some ctTag ->
                let totalLen = 4 + 12 + 2 + descrBytes.Length + ctTag.Length
                let outPtr = allocLocalOffHeap (int64 totalLen)
                if outPtr = 0L then
                    setLastError ErrorNotEnoughMemory
                    0L
                else
                    ptrWrite8 (outPtr + 0L) 0x44 // 'D'
                    ptrWrite8 (outPtr + 1L) 0x50 // 'P'
                    ptrWrite8 (outPtr + 2L) 0x56 // 'V'
                    ptrWrite8 (outPtr + 3L) 0x31 // '1'
                    copyBytesToRaw nonce 0 (outPtr + 4L) 12
                    ptrWrite16 (outPtr + 16L) descrBytes.Length
                    if descrBytes.Length > 0 then copyBytesToRaw descrBytes 0 (outPtr + 18L) descrBytes.Length
                    copyBytesToRaw ctTag 0 (outPtr + 18L + int64 descrBytes.Length) ctTag.Length
                    ptrWrite32 (pDataOut + 0L) totalLen
                    ptrWrite64 (pDataOut + 8L) outPtr
                    1L

/// `CryptUnprotectData`: DPAPI AES-256-GCM decryption; fails closed on wrong domain/entropy/tamper!
let cryptUnprotectData
    (pDataIn: int64)
    (ppszDataDescr: int64)
    (pOptionalEntropy: int64)
    (_pvReserved: int64)
    (_pPromptStruct: int64)
    (_dwFlags: int64)
    (pDataOut: int64) : int64 =
    if pDataIn = 0L || pDataOut = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let inLen = ptrRead32 (pDataIn + 0L)
        let inPtr = ptrRead64 (pDataIn + 8L)
        if inLen < 34 || inPtr = 0L then
            setLastError ErrorInvalidData
            0L
        else
            let raw = copyRawToBytes inPtr inLen
            if raw.[0] <> 0x44uy || raw.[1] <> 0x50uy || raw.[2] <> 0x56uy || raw.[3] <> 0x31uy then
                setLastError ErrorInvalidData
                0L
            else
                let nonce = Array.sub raw 4 12
                let dLen = int raw.[16] ||| (int raw.[17] <<< 8)
                if 18 + dLen + 16 > inLen then
                    setLastError ErrorInvalidData
                    0L
                else
                    let descrBytes = Array.sub raw 18 dLen
                    let ctTag = Array.sub raw (18 + dLen) (inLen - 18 - dLen)
                    let entropy =
                        if pOptionalEntropy <> 0L then
                            let el = ptrRead32 (pOptionalEntropy + 0L)
                            let ep = ptrRead64 (pOptionalEntropy + 8L)
                            if el > 0 && ep <> 0L then copyRawToBytes ep el else [||]
                        else [||]
                    let key = deriveDpapiKey entropy
                    let aad = Array.concat [ [| 0x44uy; 0x50uy; 0x56uy; 0x31uy |]; descrBytes ]
                    match cryptoAeadOp true false key nonce aad ctTag with
                    | None ->
                        setLastError ErrorInvalidData
                        0L
                    | Some pt ->
                        let outPtr = allocLocalOffHeap (int64 (max 1 pt.Length))
                        if outPtr = 0L then
                            setLastError ErrorNotEnoughMemory
                            0L
                        else
                            if pt.Length > 0 then copyBytesToRaw pt 0 outPtr pt.Length
                            ptrWrite32 (pDataOut + 0L) pt.Length
                            ptrWrite64 (pDataOut + 8L) outPtr
                            if ppszDataDescr <> 0L then
                                let dPtr = allocLocalOffHeap (int64 ((dLen + 1) * 2))
                                if dPtr <> 0L then
                                    let mutable k = 0
                                    while k < dLen do ptrWrite16 (dPtr + int64 (k * 2)) (int descrBytes.[k]); k <- k + 1
                                    ptrWrite16 (dPtr + int64 (dLen * 2)) 0
                                ptrWrite64 ppszDataDescr dPtr
                            1L

// ============================================================================
// PART 2: `dnsapi.dll` (Capability-Gated on `Net/1` DNS Grant)
// ============================================================================

[<NoEquality; NoComparison>]
type private DnsEntry = {
    mutable Active: bool
    mutable Name: string
    mutable RecordType: int
    mutable Ttl: int
    mutable Ipv4: int          // Network byte order u32
    mutable Ipv6: byte[]       // 16 bytes
    mutable Text: string       // CNAME or TXT payload
}

[<NoEquality; NoComparison>]
type private DnsAllocEntry = {
    mutable Active: bool
    mutable Addr: int64
    mutable Buf: BufRef option
}

let mutable private dnsTable : DnsEntry[] = Array.init 32 (fun _ ->
    { Active = false; Name = ""; RecordType = 0; Ttl = 300; Ipv4 = 0; Ipv6 = [||]; Text = "" })
let mutable private dnsCount = 0

let mutable private dnsAllocs : DnsAllocEntry[] = Array.init 32 (fun _ -> { Active = false; Addr = 0L; Buf = None })
let mutable private dnsAllocCount = 0

let registerDnsRecordA (host: string) (ipv4HostOrder: int) (ttl: int) : unit =
    // Convert host-order a.b.c.d (e.g. 0x0A000001 = 10.0.0.1) to Win32 IP4_ADDRESS (little-endian bytes: a,b,c,d)
    let b0 = (ipv4HostOrder >>> 24) &&& 0xFF
    let b1 = (ipv4HostOrder >>> 16) &&& 0xFF
    let b2 = (ipv4HostOrder >>> 8) &&& 0xFF
    let b3 = ipv4HostOrder &&& 0xFF
    let ip4Net = b0 ||| (b1 <<< 8) ||| (b2 <<< 16) ||| (b3 <<< 24)
    palLockEnter ()
    if dnsCount = dnsTable.Length then
        let old = dnsTable.Length
        dnsTable <- Array.init (old * 2) (fun idx ->
            if idx < old then dnsTable.[idx]
            else { Active = false; Name = ""; RecordType = 0; Ttl = 300; Ipv4 = 0; Ipv6 = [||]; Text = "" })
    let e = dnsTable.[dnsCount]
    e.Active <- true
    e.Name <- host
    e.RecordType <- DnsTypeA
    e.Ttl <- if ttl > 0 then ttl else 300
    e.Ipv4 <- ip4Net
    e.Ipv6 <- [||]
    e.Text <- ""
    dnsCount <- dnsCount + 1
    palLockExit ()

let registerDnsRecordText (host: string) (recType: int) (text: string) (ttl: int) : unit =
    palLockEnter ()
    if dnsCount = dnsTable.Length then
        let old = dnsTable.Length
        dnsTable <- Array.init (old * 2) (fun idx ->
            if idx < old then dnsTable.[idx]
            else { Active = false; Name = ""; RecordType = 0; Ttl = 300; Ipv4 = 0; Ipv6 = [||]; Text = "" })
    let e = dnsTable.[dnsCount]
    e.Active <- true
    e.Name <- host
    e.RecordType <- recType
    e.Ttl <- if ttl > 0 then ttl else 300
    e.Ipv4 <- 0
    e.Ipv6 <- [||]
    e.Text <- text
    dnsCount <- dnsCount + 1
    palLockExit ()

let private doDnsQuery (host: string) (wType: int) (isWide: bool) (ppQueryResults: int64) : int64 =
    if ppQueryResults = 0L || host.Length = 0 then
        int64 ErrorInvalidParameter
    else
        ptrWrite64 ppQueryResults 0L
        palLockEnter ()
        if (netCapMask &&& NetCapDns) = 0L then
            netCapDenials <- netCapDenials + 1L
            palLockExit ()
            int64 ErrorAccessDenied
        else
            let matches = ResizeArray<DnsEntry>()
            let mutable i = 0
            while i < dnsCount do
                let e = dnsTable.[i]
                if e.Active && strEqIgnoreCase e.Name host && (wType = 0 || e.RecordType = wType) then
                    matches.Add(e)
                i <- i + 1
            palLockExit ()
            if matches.Count = 0 then
                int64 DnsErrorRcodeNameError
            else
                // Pack all matched DNS_RECORDs + string payloads into one off-heap EnvBuf!
                let recStride = 64
                let strStride = 128
                let totalBytes = matches.Count * (recStride + strStride * 2)
                match allocRaw (int64 totalBytes) with
                | None -> int64 ErrorNotEnoughMemory
                | Some b ->
                    let baseAddr = addr b
                    let mutable k = 0
                    while k < matches.Count do
                        let m = matches.[k]
                        let recAddr = baseAddr + int64 (k * recStride)
                        let nextAddr = if k + 1 < matches.Count then baseAddr + int64 ((k + 1) * recStride) else 0L
                        let nameAddr = baseAddr + int64 (matches.Count * recStride + k * strStride * 2)
                        let textAddr = nameAddr + int64 strStride
                        if isWide then
                            let _ = writeWideStr nameAddr 63 m.Name
                            let _ = writeWideStr textAddr 63 m.Text
                            ()
                        else
                            let _ = writeAsciiStr nameAddr 127 m.Name
                            let _ = writeAsciiStr textAddr 127 m.Text
                            ()
                        ptrWrite64 (recAddr + 0L) nextAddr
                        ptrWrite64 (recAddr + 8L) nameAddr
                        ptrWrite16 (recAddr + 16L) m.RecordType
                        ptrWrite32 (recAddr + 20L) 0x00002009 // Section=Answer(1), CharSet=Unicode/Utf8
                        ptrWrite32 (recAddr + 24L) m.Ttl
                        ptrWrite32 (recAddr + 28L) 0
                        if m.RecordType = DnsTypeA then
                            ptrWrite16 (recAddr + 18L) 4
                            ptrWrite32 (recAddr + 32L) m.Ipv4
                        elif m.RecordType = DnsTypeAaaa && m.Ipv6.Length = 16 then
                            ptrWrite16 (recAddr + 18L) 16
                            copyBytesToRaw m.Ipv6 0 (recAddr + 32L) 16
                        elif m.RecordType = DnsTypeCname then
                            ptrWrite16 (recAddr + 18L) 8
                            ptrWrite64 (recAddr + 32L) textAddr
                        elif m.RecordType = DnsTypeTxt then
                            ptrWrite16 (recAddr + 18L) 16
                            ptrWrite32 (recAddr + 32L) 1
                            ptrWrite64 (recAddr + 40L) textAddr
                        k <- k + 1
                    palLockEnter ()
                    let mutable slot = -1
                    let mutable s = 0
                    while s < dnsAllocCount && slot < 0 do
                        if not dnsAllocs.[s].Active then slot <- s
                        s <- s + 1
                    if slot < 0 then
                        if dnsAllocCount = dnsAllocs.Length then
                            let old = dnsAllocs.Length
                            dnsAllocs <- Array.init (old * 2) (fun idx ->
                                if idx < old then dnsAllocs.[idx] else { Active = false; Addr = 0L; Buf = None })
                        slot <- dnsAllocCount
                        dnsAllocCount <- dnsAllocCount + 1
                    dnsAllocs.[slot].Active <- true
                    dnsAllocs.[slot].Addr <- baseAddr
                    dnsAllocs.[slot].Buf <- Some b
                    palLockExit ()
                    ptrWrite64 ppQueryResults baseAddr
                    0L

let dnsQueryW (pszName: int64) (wType: int64) (_options: int64) (_pExtra: int64) (ppQueryResults: int64) (_pReserved: int64) : int64 =
    let host = readWideString pszName 256
    doDnsQuery host (int (wType &&& 0xFFFFL)) true ppQueryResults

let dnsQueryUtf8 (pszName: int64) (wType: int64) (_options: int64) (_pExtra: int64) (ppQueryResults: int64) (_pReserved: int64) : int64 =
    let host = readUtf8String pszName 256
    doDnsQuery host (int (wType &&& 0xFFFFL)) false ppQueryResults

let dnsRecordListFree (pRecordList: int64) (_freeType: int64) : unit =
    if pRecordList <> 0L then
        palLockEnter ()
        let mutable i = 0
        while i < dnsAllocCount do
            if dnsAllocs.[i].Active && dnsAllocs.[i].Addr = pRecordList then
                match dnsAllocs.[i].Buf with Some b -> release b | None -> ()
                dnsAllocs.[i].Active <- false
                dnsAllocs.[i].Addr <- 0L
                dnsAllocs.[i].Buf <- None
            i <- i + 1
        palLockExit ()

// ============================================================================
// PART 3: `iphlpapi.dll` (Capability-Gated on `Net/1` Interface Grant)
// ============================================================================

[<NoEquality; NoComparison>]
type private GrantedAdapter = {
    mutable Active: bool
    mutable IfIndex: int
    mutable Name: string
    mutable FriendlyName: string
    mutable IpStr: string
    mutable MaskStr: string
    mutable DnsStr: string
    mutable Mtu: int
    mutable IfType: int
    mutable Mac: byte[]
}

let mutable private adapters : GrantedAdapter[] = Array.init 8 (fun _ ->
    { Active = false; IfIndex = 0; Name = ""; FriendlyName = ""; IpStr = ""; MaskStr = ""; DnsStr = ""; Mtu = 1500; IfType = 6; Mac = [||] })
let mutable private adapterCount = 0

let registerGrantedAdapter (ifIndex: int) (name: string) (friendly: string) (ipStr: string) (maskStr: string) (dnsStr: string) (mtu: int) : unit =
    palLockEnter ()
    if adapterCount = adapters.Length then
        let old = adapters.Length
        adapters <- Array.init (old * 2) (fun idx ->
            if idx < old then adapters.[idx]
            else { Active = false; IfIndex = 0; Name = ""; FriendlyName = ""; IpStr = ""; MaskStr = ""; DnsStr = ""; Mtu = 1500; IfType = 6; Mac = [||] })
    let a = adapters.[adapterCount]
    a.Active <- true
    a.IfIndex <- ifIndex
    a.Name <- name
    a.FriendlyName <- friendly
    a.IpStr <- ipStr
    a.MaskStr <- maskStr
    a.DnsStr <- dnsStr
    a.Mtu <- if mtu > 0 then mtu else 1500
    a.IfType <- 6 // IF_TYPE_ETHERNET_CSMACD
    a.Mac <- [| 0x02uy; 0x52uy; 0x42uy; 0x54uy; 0x00uy; byte (ifIndex &&& 0xFF) |]
    adapterCount <- adapterCount + 1
    palLockExit ()

let getAdaptersAddresses (_family: int64) (_flags: int64) (_reserved: int64) (adapterAddresses: int64) (sizePointer: int64) : int64 =
    if sizePointer = 0L then int64 ErrorInvalidParameter
    else
        palLockEnter ()
        if (netCapMask &&& NetCapIfaces) = 0L then
            netCapDenials <- netCapDenials + 1L
            palLockExit ()
            ptrWrite32 sizePointer 0
            int64 ErrorAccessDenied
        elif adapterCount = 0 then
            palLockExit ()
            ptrWrite32 sizePointer 0
            int64 ErrorNoDataNet
        else
            let perAdapter = 512
            let needed = adapterCount * perAdapter
            let avail = ptrRead32 sizePointer
            if adapterAddresses = 0L || avail < needed then
                palLockExit ()
                ptrWrite32 sizePointer needed
                int64 ErrorBufferOverflow
            else
                zeroRaw adapterAddresses (int64 needed)
                let mutable i = 0
                while i < adapterCount do
                    let a = adapters.[i]
                    let p = adapterAddresses + int64 (i * perAdapter)
                    let nextP = if i + 1 < adapterCount then adapterAddresses + int64 ((i + 1) * perAdapter) else 0L
                    let namePtr = p + 256L
                    let friendlyPtr = p + 320L
                    let _ = writeAsciiStr namePtr 63 a.Name
                    let _ = writeWideStr friendlyPtr 63 a.FriendlyName
                    // IP_ADAPTER_ADDRESSES_LH standard x64 offsets
                    ptrWrite32 (p + 0L) 256             // Length
                    ptrWrite32 (p + 4L) a.IfIndex       // IfIndex
                    ptrWrite64 (p + 8L) nextP           // Next
                    ptrWrite64 (p + 16L) namePtr        // AdapterName
                    ptrWrite64 (p + 88L) friendlyPtr    // FriendlyName
                    if a.Mac.Length >= 6 then copyBytesToRaw a.Mac 0 (p + 104L) 6
                    ptrWrite32 (p + 112L) 6             // PhysicalAddressLength
                    ptrWrite32 (p + 120L) a.Mtu         // Mtu
                    ptrWrite32 (p + 124L) a.IfType      // IfType
                    ptrWrite32 (p + 128L) 1             // IfOperStatusUp = 1
                    i <- i + 1
                palLockExit ()
                ptrWrite32 sizePointer needed
                0L

let getAdaptersInfo (adapterInfo: int64) (sizePointer: int64) : int64 =
    if sizePointer = 0L then int64 ErrorInvalidParameter
    else
        palLockEnter ()
        if (netCapMask &&& NetCapIfaces) = 0L then
            netCapDenials <- netCapDenials + 1L
            palLockExit ()
            ptrWrite32 sizePointer 0
            int64 ErrorAccessDenied
        elif adapterCount = 0 then
            palLockExit ()
            ptrWrite32 sizePointer 0
            int64 ErrorNoDataNet
        else
            let perAdapter = 704
            let needed = adapterCount * perAdapter
            let avail = ptrRead32 sizePointer
            if adapterInfo = 0L || avail < needed then
                palLockExit ()
                ptrWrite32 sizePointer needed
                int64 ErrorBufferOverflow
            else
                zeroRaw adapterInfo (int64 needed)
                let mutable i = 0
                while i < adapterCount do
                    let a = adapters.[i]
                    let p = adapterInfo + int64 (i * perAdapter)
                    let nextP = if i + 1 < adapterCount then adapterInfo + int64 ((i + 1) * perAdapter) else 0L
                    ptrWrite64 (p + 0L) nextP
                    ptrWrite32 (p + 8L) a.IfIndex
                    let _ = writeAsciiStr (p + 12L) 260 a.Name
                    let _ = writeAsciiStr (p + 272L) 132 a.FriendlyName
                    ptrWrite32 (p + 404L) 6
                    if a.Mac.Length >= 6 then copyBytesToRaw a.Mac 0 (p + 408L) 6
                    ptrWrite32 (p + 416L) a.IfIndex
                    ptrWrite32 (p + 420L) a.IfType
                    ptrWrite32 (p + 424L) 1
                    ptrWrite64 (p + 432L) (p + 440L)
                    // IP_ADDR_STRING at +440: +0 Next(8), +8 IpAddress(16), +24 IpMask(16)
                    let _ = writeAsciiStr (p + 448L) 16 a.IpStr
                    let _ = writeAsciiStr (p + 464L) 16 a.MaskStr
                    i <- i + 1
                palLockExit ()
                ptrWrite32 sizePointer needed
                0L

let getBestInterfaceEx (_pDestAddr: int64) (pdwBestIfIndex: int64) : int64 =
    if pdwBestIfIndex = 0L then int64 ErrorInvalidParameter
    else
        palLockEnter ()
        if (netCapMask &&& NetCapIfaces) = 0L then
            netCapDenials <- netCapDenials + 1L
            palLockExit ()
            int64 ErrorAccessDenied
        elif adapterCount = 0 then
            palLockExit ()
            int64 ErrorNoDataNet
        else
            let idx = adapters.[0].IfIndex
            palLockExit ()
            ptrWrite32 pdwBestIfIndex idx
            0L

let getNetworkParams (pFixedInfo: int64) (pOutBufLen: int64) : int64 =
    if pOutBufLen = 0L then int64 ErrorInvalidParameter
    else
        palLockEnter ()
        if (netCapMask &&& NetCapIfaces) = 0L then
            netCapDenials <- netCapDenials + 1L
            palLockExit ()
            ptrWrite32 pOutBufLen 0
            int64 ErrorAccessDenied
        else
            let needed = 640
            let avail = ptrRead32 pOutBufLen
            if pFixedInfo = 0L || avail < needed then
                palLockExit ()
                ptrWrite32 pOutBufLen needed
                int64 ErrorBufferOverflow
            else
                zeroRaw pFixedInfo (int64 needed)
                let dnsIp = if adapterCount > 0 && adapters.[0].DnsStr.Length > 0 then adapters.[0].DnsStr else "10.0.0.53"
                let _ = writeAsciiStr (pFixedInfo + 0L) 132 "rbt-guest"
                let _ = writeAsciiStr (pFixedInfo + 132L) 132 "rbt.local"
                ptrWrite64 (pFixedInfo + 264L) (pFixedInfo + 272L)
                let _ = writeAsciiStr (pFixedInfo + 280L) 16 dnsIp
                palLockExit ()
                ptrWrite32 pOutBufLen needed
                0L

let notifyAddrChange (hOut: int64) (overlapped: int64) : int64 =
    palLockEnter ()
    if (netCapMask &&& NetCapIfaces) = 0L then
        netCapDenials <- netCapDenials + 1L
        palLockExit ()
        int64 ErrorAccessDenied
    else
        palLockExit ()
        if hOut <> 0L then ptrWrite64 hOut 0L
        if overlapped <> 0L then int64 ErrorIoPending else 0L

// ============================================================================
// PART 4: `winhttp.dll` (Net/1 Capability + Real rbt-tls TLS 1.3 + EnvBuf Stream)
// ============================================================================

type private HttpHandleKind =
    | Session = 1
    | Connect = 2
    | Request = 3

[<NoEquality; NoComparison>]
type private HttpRoute = {
    mutable Active: bool
    mutable Host: string
    mutable Port: int
    mutable Path: string
    mutable StatusCode: int
    mutable ContentType: string
    mutable Body: byte[]
    mutable RequireTls: bool
    mutable ServerCertDer: byte[]
    mutable ServerScalar: byte[]
}

[<NoEquality; NoComparison>]
type private HttpObj = {
    mutable Active: bool
    mutable Kind: HttpHandleKind
    mutable ParentId: int
    mutable UserAgent: string
    mutable Host: string
    mutable Port: int
    mutable Verb: string
    mutable Path: string
    mutable Secure: bool
    mutable ReqHeaders: string
    mutable StatusCode: int
    mutable RespContentType: string
    mutable RespRawHeaders: string
    mutable RespBuf: BufRef option
    mutable RespLen: int
    mutable RespPos: int
    mutable Received: bool
    mutable TlsNegotiatedVersion: int
}

let private mkEmptyHttpObj () : HttpObj =
    { Active = false
      Kind = HttpHandleKind.Session
      ParentId = -1
      UserAgent = ""
      Host = ""
      Port = 80
      Verb = "GET"
      Path = "/"
      Secure = false
      ReqHeaders = ""
      StatusCode = 0
      RespContentType = ""
      RespRawHeaders = ""
      RespBuf = None
      RespLen = 0
      RespPos = 0
      Received = false
      TlsNegotiatedVersion = 0 }

let mutable private httpRoutes : HttpRoute[] = Array.init 16 (fun _ ->
    { Active = false; Host = ""; Port = 443; Path = "/"; StatusCode = 200; ContentType = "text/plain"; Body = [||]; RequireTls = false; ServerCertDer = [||]; ServerScalar = [||] })
let mutable private httpRouteCount = 0

let mutable private httpObjs : HttpObj[] = Array.init 32 (fun _ -> mkEmptyHttpObj ())
let mutable private httpObjCount = 0

[<Literal>]
let private HttpHandleTag = 0x5748545000000000L

let private encodeHttpHandle (id: int) : int64 = HttpHandleTag ||| int64 (id + 1)
let private decodeHttpHandle (h: int64) : int =
    if (h &&& 0xFFFFFFFF00000000L) <> HttpHandleTag then -1
    else
        let id = int (h &&& 0xFFFFFFFFL) - 1
        if id >= 0 && id < httpObjCount && httpObjs.[id].Active then id else -1

let private allocHttpObjLocked () : int =
    let mutable i = 0
    let mutable found = -1
    while i < httpObjCount && found < 0 do
        if not httpObjs.[i].Active then found <- i
        i <- i + 1
    if found >= 0 then found
    else
        if httpObjCount = httpObjs.Length then
            let old = httpObjs.Length
            httpObjs <- Array.init (old * 2) (fun idx -> if idx < old then httpObjs.[idx] else mkEmptyHttpObj ())
        let idx = httpObjCount
        httpObjCount <- httpObjCount + 1
        idx

/// Register a Net/1 HTTP or HTTPS (real rbt-tls TLS 1.3!) endpoint for loopback/verification.
let registerHttpEndpoint
    (host: string)
    (port: int)
    (path: string)
    (statusCode: int)
    (contentType: string)
    (body: byte[])
    (serverCertDer: byte[])
    (serverScalar: byte[]) : unit =
    palLockEnter ()
    if httpRouteCount = httpRoutes.Length then
        let old = httpRoutes.Length
        httpRoutes <- Array.init (old * 2) (fun idx ->
            if idx < old then httpRoutes.[idx]
            else { Active = false; Host = ""; Port = 443; Path = "/"; StatusCode = 200; ContentType = "text/plain"; Body = [||]; RequireTls = false; ServerCertDer = [||]; ServerScalar = [||] })
    let r = httpRoutes.[httpRouteCount]
    r.Active <- true
    r.Host <- host
    r.Port <- port
    r.Path <- path
    r.StatusCode <- statusCode
    r.ContentType <- contentType
    r.Body <- body
    r.RequireTls <- serverCertDer.Length > 0 && serverScalar.Length = 32
    r.ServerCertDer <- serverCertDer
    r.ServerScalar <- serverScalar
    httpRouteCount <- httpRouteCount + 1
    palLockExit ()

/// Execute a REAL `Fsssl.Connection` TLS 1.3 client <-> server handshake + encrypted HTTP
/// exchange, verifying the server certificate chain against `NtTrust`!
let private runRealTls13Exchange
    (host: string)
    (serverCertDer: byte[])
    (serverScalar: byte[])
    (reqPayload: byte[])
    (respPayload: byte[]) : byte[] option * int =
    match activeTrustGrant with
    | None -> (None, 0) // Fail closed: zero ambient roots!
    | Some grant ->
        try
            let crypto = makeCryptoProvider ()
            let sigSchemes =
                [ SignatureScheme.ecdsa_secp256r1_sha256
                  SignatureScheme.ecdsa_secp384r1_sha384
                  SignatureScheme.rsa_pss_rsae_sha256
                  SignatureScheme.rsa_pkcs1_sha256 ]
            let tls13Suites =
                [ CipherSuite.TLS_AES_128_GCM_SHA256
                  CipherSuite.TLS_AES_256_GCM_SHA384 ]
            let clientCfg : ClientConfig =
                { ServerName = Some host
                  CipherSuites = tls13Suites
                  SupportedGroups = preferredTlsGroups
                  SupportedSignatureSchemes = sigSchemes
                  VerifyCertificate = fun chain -> NtTrust.verify grant (Some host) chain
                  ClientCertificate = None
                  KeyShareGroups = Some [ List.head preferredTlsGroups ]
                  Resume = None
                  EarlyData = None }
            let serverCfg : ServerConfig =
                { Certificate = [ serverCertDer ]
                  SignatureScheme = SignatureScheme.ecdsa_secp256r1_sha256
                  Sign = fun data -> encodeEcdsaSigDer (p256SignRawSha256 serverScalar data)
                  CipherSuites = tls13Suites
                  SupportedGroups = preferredTlsGroups
                  SupportedSignatureSchemes = sigSchemes
                  RequestClientCertificate = false
                  VerifyClientCertificate = fun _ -> true
                  Tickets = None
                  MaxEarlyDataSize = 0
                  AntiReplay = None }

            let cli = TlsConnection.CreateClient(crypto, clientCfg)
            let srv = TlsConnection.CreateServer(crypto, serverCfg)

            let mutable c2s = cli.Start()
            let mutable s2c : byte[] = [||]
            let mutable failed = false
            let mutable rounds = 0
            while rounds < 8 && not failed && (not cli.IsHandshakeComplete || not srv.IsHandshakeComplete) do
                if c2s.Length > 0 then
                    let r = srv.Receive(c2s)
                    c2s <- [||]
                    for ev in r.Events do
                        match ev with
                        | LocalFatalAlert _ -> failed <- true
                        | PeerAlert (lvl, _) when lvl = AlertLevel.fatal -> failed <- true
                        | _ -> ()
                    if r.Send.Length > 0 then s2c <- Array.append s2c r.Send
                if not failed && s2c.Length > 0 then
                    let r = cli.Receive(s2c)
                    s2c <- [||]
                    for ev in r.Events do
                        match ev with
                        | LocalFatalAlert _ -> failed <- true
                        | PeerAlert (lvl, _) when lvl = AlertLevel.fatal -> failed <- true
                        | _ -> ()
                    if r.Send.Length > 0 then c2s <- Array.append c2s r.Send
                rounds <- rounds + 1

            if failed || not cli.IsHandshakeComplete || not srv.IsHandshakeComplete then
                (None, 0)
            else
                // Encrypt client HTTP request over TLS 1.3 -> decrypt on server
                let encReq = cli.Send(reqPayload)
                let _ = srv.Receive(encReq)
                // Encrypt server HTTP response over TLS 1.3 -> decrypt on client
                let encResp = srv.Send(respPayload)
                let decRes = cli.Receive(encResp)
                let chunks = ResizeArray<byte[]>()
                for ev in decRes.Events do
                    match ev with
                    | ApplicationData d -> chunks.Add(d)
                    | _ -> ()
                let outBytes = Array.concat (List.ofSeq chunks)
                (Some outBytes, cli.NegotiatedVersion)
        with _ ->
            (None, 0)

let winHttpOpen (pszAgentW: int64) (_dwAccessType: int64) (_pszProxyW: int64) (_pszProxyBypassW: int64) (_dwFlags: int64) : int64 =
    palLockEnter ()
    if (netCapMask &&& NetCapHttp) = 0L then
        netCapDenials <- netCapDenials + 1L
        palLockExit ()
        setLastError ErrorAccessDenied
        0L
    else
        let id = allocHttpObjLocked ()
        let o = httpObjs.[id]
        o.Active <- true
        o.Kind <- HttpHandleKind.Session
        o.ParentId <- -1
        o.UserAgent <- if pszAgentW <> 0L then readWideString pszAgentW 256 else "RBT-WinHTTP/1.0"
        palLockExit ()
        encodeHttpHandle id

let winHttpConnect (hSession: int64) (pswzServerName: int64) (nServerPort: int64) (_dwReserved: int64) : int64 =
    if pswzServerName = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let host = readWideString pswzServerName 256
        palLockEnter ()
        let sid = decodeHttpHandle hSession
        if (netCapMask &&& NetCapHttp) = 0L then
            netCapDenials <- netCapDenials + 1L
            palLockExit ()
            setLastError ErrorAccessDenied
            0L
        elif sid < 0 || httpObjs.[sid].Kind <> HttpHandleKind.Session then
            palLockExit ()
            setLastError ErrorInvalidHandle
            0L
        else
            let id = allocHttpObjLocked ()
            let o = httpObjs.[id]
            o.Active <- true
            o.Kind <- HttpHandleKind.Connect
            o.ParentId <- sid
            o.Host <- host
            o.Port <- int (nServerPort &&& 0xFFFFL)
            palLockExit ()
            encodeHttpHandle id

let winHttpOpenRequest
    (hConnect: int64)
    (pwszVerb: int64)
    (pwszObjectName: int64)
    (_pwszVersion: int64)
    (_pwszReferrer: int64)
    (_ppwszAcceptTypes: int64)
    (dwFlags: int64) : int64 =
    let verb = if pwszVerb <> 0L then readWideString pwszVerb 32 else "GET"
    let path = if pwszObjectName <> 0L then readWideString pwszObjectName 1024 else "/"
    palLockEnter ()
    let cid = decodeHttpHandle hConnect
    if (netCapMask &&& NetCapHttp) = 0L then
        netCapDenials <- netCapDenials + 1L
        palLockExit ()
        setLastError ErrorAccessDenied
        0L
    elif cid < 0 || httpObjs.[cid].Kind <> HttpHandleKind.Connect then
        palLockExit ()
        setLastError ErrorInvalidHandle
        0L
    else
        let host = httpObjs.[cid].Host
        let port =
            let p = httpObjs.[cid].Port
            if p > 0 then p
            elif (dwFlags &&& WinHttpFlagSecure) <> 0L then 443
            else 80
        let id = allocHttpObjLocked ()
        let o = httpObjs.[id]
        o.Active <- true
        o.Kind <- HttpHandleKind.Request
        o.ParentId <- cid
        o.Host <- host
        o.Port <- port
        o.Verb <- if verb.Length > 0 then verb else "GET"
        o.Path <- if path.Length > 0 then path else "/"
        o.Secure <- (dwFlags &&& WinHttpFlagSecure) <> 0L
        o.ReqHeaders <- ""
        o.StatusCode <- 0
        o.RespContentType <- ""
        o.RespRawHeaders <- ""
        o.RespBuf <- None
        o.RespLen <- 0
        o.RespPos <- 0
        o.Received <- false
        o.TlsNegotiatedVersion <- 0
        palLockExit ()
        encodeHttpHandle id

let winHttpAddRequestHeaders (hRequest: int64) (lpszHeaders: int64) (dwHeadersLength: int64) (_dwModifiers: int64) : int64 =
    if lpszHeaders = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let maxC =
            let l = int dwHeadersLength
            if l <= 0 then 2048 else min l 2048
        let hdr = readWideString lpszHeaders maxC
        palLockEnter ()
        let rid = decodeHttpHandle hRequest
        let ok = rid >= 0 && httpObjs.[rid].Kind = HttpHandleKind.Request
        if ok then
            httpObjs.[rid].ReqHeaders <- httpObjs.[rid].ReqHeaders + hdr + "\r\n"
        palLockExit ()
        if ok then 1L
        else
            setLastError ErrorInvalidHandle
            0L

let winHttpSendRequest
    (hRequest: int64)
    (lpszHeaders: int64)
    (dwHeadersLength: int64)
    (_lpOptional: int64)
    (_dwOptionalLength: int64)
    (_dwTotalLength: int64)
    (_dwContext: int64) : int64 =
    if lpszHeaders <> 0L then
        let _ = winHttpAddRequestHeaders hRequest lpszHeaders dwHeadersLength 0L
        ()
    palLockEnter ()
    let rid = decodeHttpHandle hRequest
    if (netCapMask &&& NetCapHttp) = 0L then
        netCapDenials <- netCapDenials + 1L
        palLockExit ()
        setLastError ErrorAccessDenied
        0L
    elif rid < 0 || httpObjs.[rid].Kind <> HttpHandleKind.Request then
        palLockExit ()
        setLastError ErrorInvalidHandle
        0L
    else
        let req = httpObjs.[rid]
        let host = req.Host
        let port = req.Port
        let path = req.Path
        let secure = req.Secure
        let verb = req.Verb
        let mutable routeOpt : HttpRoute option = None
        let mutable i = 0
        while i < httpRouteCount && routeOpt.IsNone do
            let r = httpRoutes.[i]
            if r.Active && strEqIgnoreCase r.Host host && r.Port = port && r.Path = path then
                routeOpt <- Some r
            i <- i + 1
        palLockExit ()
        match routeOpt with
        | None ->
            setLastError ErrorWinHttpCannotConnect
            0L
        | Some rt ->
            let bodyRes, tlsVer, err =
                if secure then
                    if (netCapMask &&& NetCapTls) = 0L then
                        palLockEnter ()
                        netCapDenials <- netCapDenials + 1L
                        palLockExit ()
                        (None, 0, ErrorAccessDenied)
                    elif rt.ServerCertDer.Length = 0 || rt.ServerScalar.Length <> 32 then
                        (None, 0, ErrorWinHttpSecureFailure)
                    else
                        let reqStr = sprintf "%s %s HTTP/1.1\r\nHost: %s\r\n\r\n" verb path host
                        let reqBytes = Array.init reqStr.Length (fun k -> byte reqStr.[k])
                        match runRealTls13Exchange host rt.ServerCertDer rt.ServerScalar reqBytes rt.Body with
                        | Some decBody, ver -> (Some decBody, ver, 0)
                        | None, _ ->
                            palLockEnter ()
                            netCapDenials <- netCapDenials + 1L
                            palLockExit ()
                            (None, 0, ErrorWinHttpSecureFailure)
                else
                    (Some rt.Body, 0, 0)
            match bodyRes with
            | None ->
                setLastError err
                0L
            | Some body ->
                // Stage response body strictly off-heap via EnvBuf!
                let allocSz = max 1L (int64 body.Length)
                match allocRaw allocSz with
                | None ->
                    setLastError ErrorNotEnoughMemory
                    0L
                | Some b ->
                    if body.Length > 0 then copyBytesToRaw body 0 (addr b) body.Length
                    palLockEnter ()
                    if rid >= 0 && rid < httpObjCount && httpObjs.[rid].Active then
                        let o = httpObjs.[rid]
                        match o.RespBuf with Some oldB -> release oldB | None -> ()
                        o.RespBuf <- Some b
                        o.RespLen <- body.Length
                        o.RespPos <- 0
                        o.StatusCode <- rt.StatusCode
                        o.RespContentType <- rt.ContentType
                        o.RespRawHeaders <- sprintf "HTTP/1.1 %d OK\r\nContent-Type: %s\r\nContent-Length: %d\r\n\r\n" rt.StatusCode rt.ContentType body.Length
                        o.Received <- false
                        o.TlsNegotiatedVersion <- tlsVer
                    else
                        release b
                    palLockExit ()
                    1L

let winHttpReceiveResponse (hRequest: int64) (_lpReserved: int64) : int64 =
    palLockEnter ()
    let rid = decodeHttpHandle hRequest
    let ok = rid >= 0 && httpObjs.[rid].Kind = HttpHandleKind.Request && httpObjs.[rid].StatusCode > 0
    if ok then httpObjs.[rid].Received <- true
    palLockExit ()
    if ok then 1L
    else
        setLastError ErrorInvalidHandle
        0L

let winHttpQueryHeaders
    (hRequest: int64)
    (dwInfoLevel: int64)
    (_pwszName: int64)
    (lpBuffer: int64)
    (lpdwBufferLength: int64)
    (_lpdwIndex: int64) : int64 =
    if lpdwBufferLength = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        palLockEnter ()
        let rid = decodeHttpHandle hRequest
        let ok = rid >= 0 && httpObjs.[rid].Kind = HttpHandleKind.Request && httpObjs.[rid].Received
        let statusCode, respLen, ctype, rawHdrs =
            if ok then
                let o = httpObjs.[rid]
                (o.StatusCode, o.RespLen, o.RespContentType, o.RespRawHeaders)
            else (0, 0, "", "")
        palLockExit ()
        if not ok then
            setLastError ErrorInvalidHandle
            0L
        else
            let asNum = (dwInfoLevel &&& WinHttpQueryFlagNumber) <> 0L
            let level = dwInfoLevel &&& 0xFFFFL
            let avail = ptrRead32 lpdwBufferLength
            if asNum then
                let numVal =
                    if level = WinHttpQueryStatusCode then Some statusCode
                    elif level = WinHttpQueryContentLength then Some respLen
                    else None
                match numVal with
                | None ->
                    setLastError ErrorWinHttpHeaderNotFound
                    0L
                | Some v ->
                    if lpBuffer = 0L || avail < 4 then
                        ptrWrite32 lpdwBufferLength 4
                        setLastError ErrorInsufficientBuffer
                        0L
                    else
                        ptrWrite32 lpBuffer v
                        ptrWrite32 lpdwBufferLength 4
                        1L
            else
                let strVal =
                    if level = WinHttpQueryStatusCode then Some (sprintf "%d" statusCode)
                    elif level = WinHttpQueryContentLength then Some (sprintf "%d" respLen)
                    elif level = WinHttpQueryContentType then Some ctype
                    elif level = WinHttpQueryRawHeadersCrlf then Some rawHdrs
                    else None
                match strVal with
                | None ->
                    setLastError ErrorWinHttpHeaderNotFound
                    0L
                | Some s ->
                    let byteLen = (s.Length + 1) * 2
                    if lpBuffer = 0L || avail < byteLen then
                        ptrWrite32 lpdwBufferLength byteLen
                        setLastError ErrorInsufficientBuffer
                        0L
                    else
                        let chars = writeWideStr lpBuffer (avail / 2) s
                        ptrWrite32 lpdwBufferLength (chars * 2)
                        1L

let winHttpQueryDataAvailable (hRequest: int64) (lpdwNumberOfBytesAvailable: int64) : int64 =
    if lpdwNumberOfBytesAvailable = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        palLockEnter ()
        let rid = decodeHttpHandle hRequest
        let ok, rem =
            if rid >= 0 && httpObjs.[rid].Kind = HttpHandleKind.Request && httpObjs.[rid].Received then
                (true, max 0 (httpObjs.[rid].RespLen - httpObjs.[rid].RespPos))
            else (false, 0)
        palLockExit ()
        if not ok then
            setLastError ErrorInvalidHandle
            0L
        else
            ptrWrite32 lpdwNumberOfBytesAvailable rem
            1L

let winHttpReadData (hRequest: int64) (lpBuffer: int64) (dwNumberOfBytesToRead: int64) (lpdwNumberOfBytesRead: int64) : int64 =
    let reqN = int dwNumberOfBytesToRead
    if (reqN > 0 && lpBuffer = 0L) || reqN < 0 then
        setLastError ErrorInvalidParameter
        0L
    else
        palLockEnter ()
        let rid = decodeHttpHandle hRequest
        if rid < 0 || httpObjs.[rid].Kind <> HttpHandleKind.Request || not httpObjs.[rid].Received then
            palLockExit ()
            setLastError ErrorInvalidHandle
            0L
        else
            let o = httpObjs.[rid]
            let rem = max 0 (o.RespLen - o.RespPos)
            let take = min reqN rem
            if take > 0 then
                match o.RespBuf with
                | Some b -> copyRaw lpBuffer (addr b + int64 o.RespPos) (int64 take)
                | None -> ()
                o.RespPos <- o.RespPos + take
            palLockExit ()
            if lpdwNumberOfBytesRead <> 0L then ptrWrite32 lpdwNumberOfBytesRead take
            1L

let winHttpCloseHandle (hInternet: int64) : int64 =
    palLockEnter ()
    let id = decodeHttpHandle hInternet
    if id >= 0 then
        match httpObjs.[id].RespBuf with Some b -> release b | None -> ()
        httpObjs.[id] <- mkEmptyHttpObj ()
    palLockExit ()
    if id >= 0 then 1L
    else
        setLastError ErrorInvalidHandle
        0L

let winHttpSetOption (hInternet: int64) (_dwOption: int64) (lpBuffer: int64) (dwBufferLength: int64) : int64 =
    if lpBuffer = 0L || dwBufferLength <= 0L then
        setLastError ErrorInvalidParameter
        0L
    elif hInternet <> 0L && decodeHttpHandle hInternet < 0 then
        setLastError ErrorInvalidHandle
        0L
    else
        1L

let winHttpGetIEProxyConfigForCurrentUser (pProxyConfig: int64) : int64 =
    if pProxyConfig = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        // WINHTTP_CURRENT_USER_IE_PROXY_CONFIG (32 bytes on x64): zero ambient IE proxy leakage!
        zeroRaw pProxyConfig 32L
        1L

let winHttpGetProxyForUrl (hSession: int64) (lpcwszUrl: int64) (_pAutoProxyOptions: int64) (pProxyInfo: int64) : int64 =
    if lpcwszUrl = 0L || pProxyInfo = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        palLockEnter ()
        let sid = decodeHttpHandle hSession
        let capOk = (netCapMask &&& NetCapHttp) <> 0L
        if not capOk then netCapDenials <- netCapDenials + 1L
        palLockExit ()
        if not capOk then
            setLastError ErrorAccessDenied
            0L
        elif sid < 0 then
            setLastError ErrorInvalidHandle
            0L
        else
            // WINHTTP_PROXY_INFO (24 bytes on x64): dwAccessType = NO_PROXY, lpszProxy = NULL, lpszProxyBypass = NULL
            zeroRaw pProxyInfo 24L
            ptrWrite32 (pProxyInfo + 0L) (int WinHttpAccessTypeNoProxy)
            1L

// ============================================================================
// Test PKI Minting & Reset Helpers
// ============================================================================

/// Mint a real cryptographically signed P-256 CA Root + Leaf cert pair for `host`,
/// optionally granting the Root CA into `NtTrust`, and write the Leaf DER (and Root DER)
/// into caller-provided buffers (returns Leaf DER length). Also registers an HTTPS WinHTTP endpoint!
let setupTestPkiAndHttps
    (host: string)
    (port: int)
    (path: string)
    (body: byte[])
    (grantRoot: bool)
    (seed: byte)
    (outLeafDerAddr: int64)
    (outLeafCap: int)
    (outRootDerAddr: int64)
    (outRootCap: int) : int =
    let caScalar = makeDeterministicScalar seed
    let leafScalar = makeDeterministicScalar (byte (int seed + 41))
    let caCn = sprintf "RBT Test Root CA %d" (int seed)
    let caDer = buildP256TestCert (byte (int seed + 1)) caCn caCn caScalar caScalar true None
    let leafDer = buildP256TestCert (byte (int seed + 2)) host caCn leafScalar caScalar false (Some host)
    if grantRoot then
        let _ = grantTrustRootDer caDer
        ()
    registerHttpEndpoint host port path 200 "application/json" body leafDer leafScalar
    if outLeafDerAddr <> 0L && outLeafCap >= leafDer.Length then
        copyBytesToRaw leafDer 0 outLeafDerAddr leafDer.Length
    if outRootDerAddr <> 0L && outRootCap >= caDer.Length then
        copyBytesToRaw caDer 0 outRootDerAddr caDer.Length
    leafDer.Length

let resetForTests () : unit =
    palLockEnter ()
    let mutable i = 0
    while i < certCtxCount do
        match certCtxs.[i].Buf with Some b -> release b | None -> ()
        certCtxs.[i] <- mkEmptyCertCtx ()
        i <- i + 1
    certCtxCount <- 0
    let mutable s = 0
    while s < certStoreCount do certStores.[s] <- mkEmptyCertStore (); s <- s + 1
    certStoreCount <- 0
    let mutable c = 0
    while c < chainCtxCount do
        match chainCtxs.[c].Buf with Some b -> release b | None -> ()
        chainCtxs.[c] <- mkEmptyChainCtx ()
        c <- c + 1
    chainCtxCount <- 0
    let mutable d = 0
    while d < dnsAllocCount do
        match dnsAllocs.[d].Buf with Some b -> release b | None -> ()
        dnsAllocs.[d] <- { Active = false; Addr = 0L; Buf = None }
        d <- d + 1
    dnsAllocCount <- 0
    dnsCount <- 0
    adapterCount <- 0
    let mutable h = 0
    while h < httpObjCount do
        match httpObjs.[h].RespBuf with Some b -> release b | None -> ()
        httpObjs.[h] <- mkEmptyHttpObj ()
        h <- h + 1
    httpObjCount <- 0
    httpRouteCount <- 0
    let mutable l = 0
    while l < localAllocCount do
        match localAllocs.[l].Buf with Some b -> release b | None -> ()
        localAllocs.[l] <- { Active = false; Addr = 0L; Buf = None }
        l <- l + 1
    localAllocCount <- 0
    netCapMask <- NetCapNone
    netCapDenials <- 0L
    dpapiDomainId <- 1L
    clockSec <- DefaultClockSec
    palLockExit ()
    clearTrustRoots ()
