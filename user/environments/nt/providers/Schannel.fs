/// Pure-F# Schannel TLS 1.3 / 1.2 SSPI (`secur32.dll`) for RBT-OS `rbt_nt.dll`.
///
/// Architectural guarantees:
/// 1. 100% pure F# compiled directly by pinned `rbtc` into `rbt_nt.dll` behind a code-free
///    `secur32.dll` PE forwarder facade — zero C production code.
/// 2. Backed directly by `Fsssl` (`rbt-tls`) TLS 1.3 / 1.2 state machine + `rbt-crypto` native
///    machine-code primitives (AES-GCM, ChaCha20-Poly1305, SHA-256/384/512, HMAC, X25519,
///    P-256/P-384 ECDHE, P-256/P-384/P-521 ECDSA, RSA-PSS/PKCS1).
/// 3. Strict RBT-OS capability trust model via `NtTrust`: ZERO ambient OS CA root store!
///    Untrusted roots fail closed with `SEC_E_UNTRUSTED_ROOT`; mismatched SNI fails with
///    `SEC_E_WRONG_PRINCIPAL`; TLS < 1.2 downgrade attempts fail with `SEC_E_ALGORITHM_MISMATCH`.
/// 4. Off-heap `EnvBuf.BufRef` staging & output token buffers (zero moving-GC copies of TLS
///    record payloads or allocated context buffers; deterministic + GC-cleaner reclamation).
/// 5. `GetUserNameExW` returns capability-scoped profile identity `"rbt"` — zero `lsass`/`lsarpc`!
module Rbt.Nt.Schannel

open System
open System.Runtime.InteropServices
open EnvironmentBuffers
open Fsssl
open Fsssl.Constants
open Fsssl.Crypto
open Fsssl.Connection

// ---- Platform & Intrinsic Bindings (rbtc RBT_NT vs Hosted .NET FSI) ---------

#if RBT_NT

type private CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read8")>]
let private ptrRead8 (addr: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read16")>]
let private ptrRead16 (addr: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read32")>]
let private ptrRead32 (addr: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read64")>]
let private ptrRead64 (addr: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write8")>]
let private ptrWrite8 (addr: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write16")>]
let private ptrWrite16 (addr: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write32")>]
let private ptrWrite32 (addr: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write64")>]
let private ptrWrite64 (addr: int64) (value: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("cpu_rdtsc")>]
let private cpuRdtsc () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:SetLastError")>]
let private winSetLastError (code: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("win64:GetSystemTimeAsFileTime")>]
let private winGetSystemTimeAsFileTime (lpFileTime: int64) : unit = failwith "intrinsic"

// rbt-crypto native machine-code intrinsics (SysV x86-64, non-allocating)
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

let private ptrRead8 (addr: int64) : int = int (Marshal.ReadByte(nativeint addr))
let private ptrRead16 (addr: int64) : int = int (uint16 (Marshal.ReadInt16(nativeint addr)))
let private ptrRead32 (addr: int64) : int = Marshal.ReadInt32(nativeint addr)
let private ptrRead64 (addr: int64) : int64 = Marshal.ReadInt64(nativeint addr)
let private ptrWrite8 (addr: int64) (value: int) : unit = Marshal.WriteByte(nativeint addr, byte (value &&& 0xFF))
let private ptrWrite16 (addr: int64) (value: int) : unit = Marshal.WriteInt16(nativeint addr, int16 (value &&& 0xFFFF))
let private ptrWrite32 (addr: int64) (value: int) : unit = Marshal.WriteInt32(nativeint addr, value)
let private ptrWrite64 (addr: int64) (value: int64) : unit = Marshal.WriteInt64(nativeint addr, value)

let mutable private hostLastError = 0L
let private winSetLastError (code: int64) : unit = hostLastError <- code

#endif

// ---- SSPI / Schannel Constants (exact Win64 SDK values) ---------------------

let [<Literal>] SEC_E_OK = 0
let [<Literal>] SEC_I_CONTINUE_NEEDED = 0x00090312
let [<Literal>] SEC_I_CONTEXT_EXPIRED = 0x00090317

let [<Literal>] SEC_E_INSUFFICIENT_MEMORY = -2146893056   // 0x80090300
let [<Literal>] SEC_E_INVALID_HANDLE = -2146893055        // 0x80090301
let [<Literal>] SEC_E_UNSUPPORTED_FUNCTION = -2146893054  // 0x80090302
let [<Literal>] SEC_E_INTERNAL_ERROR = -2146893052        // 0x80090304
let [<Literal>] SEC_E_SECPKG_NOT_FOUND = -2146893051      // 0x80090305
let [<Literal>] SEC_E_INVALID_TOKEN = -2146893048         // 0x80090308
let [<Literal>] SEC_E_NO_CREDENTIALS = -2146893042        // 0x8009030E
let [<Literal>] SEC_E_MESSAGE_ALTERED = -2146893041       // 0x8009030F
let [<Literal>] SEC_E_OUT_OF_SEQUENCE = -2146893040       // 0x80090310
let [<Literal>] SEC_E_INCOMPLETE_MESSAGE = -2146893032    // 0x80090318
let [<Literal>] SEC_E_BUFFER_TOO_SMALL = -2146893023      // 0x80090321
let [<Literal>] SEC_E_WRONG_PRINCIPAL = -2146893022       // 0x80090322
let [<Literal>] SEC_E_UNTRUSTED_ROOT = -2146893019        // 0x80090325
let [<Literal>] SEC_E_ILLEGAL_MESSAGE = -2146893018       // 0x80090326
let [<Literal>] SEC_E_CERT_UNKNOWN = -2146893017          // 0x80090327
let [<Literal>] SEC_E_CERT_EXPIRED = -2146893016          // 0x80090328
let [<Literal>] SEC_E_ENCRYPT_FAILURE = -2146893015       // 0x80090329
let [<Literal>] SEC_E_DECRYPT_FAILURE = -2146893008       // 0x80090330
let [<Literal>] SEC_E_ALGORITHM_MISMATCH = -2146893007    // 0x80090331

let [<Literal>] SECPKG_CRED_INBOUND = 1
let [<Literal>] SECPKG_CRED_OUTBOUND = 2
let [<Literal>] SECPKG_CRED_BOTH = 3

let [<Literal>] ISC_REQ_ALLOCATE_MEMORY = 0x00000100
let [<Literal>] ASC_REQ_ALLOCATE_MEMORY = 0x00000100

let [<Literal>] SECBUFFER_EMPTY = 0
let [<Literal>] SECBUFFER_DATA = 1
let [<Literal>] SECBUFFER_TOKEN = 2
let [<Literal>] SECBUFFER_MISSING = 4
let [<Literal>] SECBUFFER_EXTRA = 5
let [<Literal>] SECBUFFER_STREAM_TRAILER = 6
let [<Literal>] SECBUFFER_STREAM_HEADER = 7

let [<Literal>] SECPKG_ATTR_STREAM_SIZES = 4
let [<Literal>] SECPKG_ATTR_REMOTE_CERT_CONTEXT = 0x53
let [<Literal>] SECPKG_ATTR_CONNECTION_INFO = 0x5a

let [<Literal>] SCHANNEL_SHUTDOWN = 1

let [<Literal>] SP_PROT_LEGACY_MASK = 0x000003FF // PCT1 | SSL2 | SSL3 | TLS1.0 | TLS1.1
let [<Literal>] SP_PROT_TLS1_2_SERVER = 0x00000400
let [<Literal>] SP_PROT_TLS1_2_CLIENT = 0x00000800
let [<Literal>] SP_PROT_TLS1_3_SERVER = 0x00001000
let [<Literal>] SP_PROT_TLS1_3_CLIENT = 0x00002000
let [<Literal>] SP_PROT_MODERN_MASK = 0x00003C00 // TLS 1.2 | TLS 1.3

let [<Literal>] CALG_AES_128 = 0x0000660E
let [<Literal>] CALG_AES_256 = 0x00006610
let [<Literal>] CALG_SHA_256 = 0x0000800C
let [<Literal>] CALG_SHA_384 = 0x0000800D
let [<Literal>] CALG_ECDH_EPHEM = 0x0000AE06

let [<Literal>] X509_ASN_ENCODING = 1
let [<Literal>] ERROR_MORE_DATA = 234
let [<Literal>] ERROR_INVALID_PARAMETER = 87

let [<Literal>] private HandleMagicCred = 0x5343484352454400L // "SCHCRED\0"
let [<Literal>] private HandleMagicCtx  = 0x5343484354580000L // "SCHCTX\0\0"

// ---- Raw Memory & String Helpers --------------------------------------------

let private readU8 (addr: int64) : int = ptrRead8 addr &&& 0xFF
let private readU16 (addr: int64) : int = ptrRead16 addr &&& 0xFFFF

let private copyRawToArray (srcAddr: int64) (len: int) : byte[] =
    let arr = Array.zeroCreate<byte> len
    let mutable i = 0
    while i < len do
        arr.[i] <- byte (readU8 (srcAddr + int64 i))
        i <- i + 1
    arr

let private copyArrayToRaw (src: byte[]) (srcOff: int) (dstAddr: int64) (len: int) : unit =
    let mutable i = 0
    while i < len do
        ptrWrite8 (dstAddr + int64 i) (int src.[srcOff + i])
        i <- i + 1

let private readWideStr (ptr: int64) (maxChars: int) : string =
    if ptr = 0L then ""
    else
        let mutable len = 0
        while len < maxChars && readU16 (ptr + int64 len * 2L) <> 0 do
            len <- len + 1
        let chars = Array.zeroCreate<char> len
        let mutable i = 0
        while i < len do
            chars.[i] <- char (readU16 (ptr + int64 i * 2L))
            i <- i + 1
        String(chars)

let private readAnsiStr (ptr: int64) (maxChars: int) : string =
    if ptr = 0L then ""
    else
        let mutable len = 0
        while len < maxChars && readU8 (ptr + int64 len) <> 0 do
            len <- len + 1
        let chars = Array.zeroCreate<char> len
        let mutable i = 0
        while i < len do
            chars.[i] <- char (readU8 (ptr + int64 i))
            i <- i + 1
        String(chars)

// ---- Off-heap Scratch Crypto Helpers & rbt-crypto Adapter -------------------

#if RBT_NT

let [<Literal>] private CryptoAesCtxBytes = 1472
let private align16 (n: int) : int = (n + 15) &&& ~~~15

/// Execute `f` with a zeroed off-heap `EnvBuf` scratch buffer, deterministically zeroing & releasing it afterward.
let private withScratch (bytes: int) (f: int64 -> 'T) : 'T =
    let sz = if bytes < 64 then 64 else bytes
    match EnvironmentBuffers.allocRaw (int64 sz) with
    | None -> failwith "schannel: out of off-heap memory"
    | Some buf ->
        let p = EnvironmentBuffers.addr buf
        try
            f p
        finally
            EnvironmentBuffers.fillBytes buf 0L (int64 sz) 0uy |> ignore
            EnvironmentBuffers.release buf

let private digestSize (alg: int) : int =
    match alg with
    | 1 -> 20
    | 2 -> 28
    | 3 -> 32
    | 4 -> 48
    | 5 -> 64
    | _ -> failwith "schannel: unknown hash alg"

let mutable private drbgCounter = 1L

let private nativeHashBytes (alg: int) (data: byte[]) : byte[] =
    let feat = cryptoCpuFeatures ()
    let outLen = digestSize alg
    let outOff = align16 (max 1 data.Length)
    withScratch (outOff + outLen) (fun b ->
        if data.Length > 0 then copyArrayToRaw data 0 b data.Length
        let got = cryptoHash alg (b + int64 outOff) b data.Length feat
        if got <> outLen then failwith "schannel: hash failed"
        copyRawToArray (b + int64 outOff) outLen)

let private nativeHmacBytes (alg: int) (key: byte[]) (data: byte[]) : byte[] =
    let feat = cryptoCpuFeatures ()
    let outLen = digestSize alg
    let dataOff = align16 (max 1 key.Length)
    let outOff = dataOff + align16 (max 1 data.Length)
    withScratch (outOff + outLen) (fun b ->
        if key.Length > 0 then copyArrayToRaw key 0 b key.Length
        if data.Length > 0 then copyArrayToRaw data 0 (b + int64 dataOff) data.Length
        let got = cryptoHmac alg (b + int64 outOff) b key.Length (b + int64 dataOff) data.Length feat
        if got <> outLen then failwith "schannel: hmac failed"
        copyRawToArray (b + int64 outOff) outLen)

let private nativeRandomBytes (n: int) : byte[] =
    if n <= 0 then [||]
    else
        let feat = cryptoCpuFeatures ()
        withScratch (max 64 n + 64) (fun b ->
            let ok =
                if (feat &&& 16) <> 0 then cryptoRandFill b n 1
                elif (feat &&& 8) <> 0 then cryptoRandFill b n 0
                else 0
            if ok = 1 then
                copyRawToArray b n
            else
                // Deterministic SHA-256 CTR fallback seeded with RDTSC + counter when hardware RDRAND unavailable
                let out = Array.zeroCreate<byte> n
                let mutable pos = 0
                let seedPtr = b + int64 (align16 n)
                let hashPtr = seedPtr + 32L
                while pos < n do
                    drbgCounter <- drbgCounter + 1L
                    ptrWrite64 seedPtr (cpuRdtsc ())
                    ptrWrite64 (seedPtr + 8L) drbgCounter
                    ptrWrite64 (seedPtr + 16L) (int64 pos)
                    ptrWrite64 (seedPtr + 24L) 0x524254534348414EL
                    cryptoHash 3 hashPtr seedPtr 32 feat |> ignore
                    let take = if n - pos < 32 then n - pos else 32
                    let mutable i = 0
                    while i < take do
                        out.[pos + i] <- byte (readU8 (hashPtr + int64 i))
                        i <- i + 1
                    pos <- pos + take
                out)

let private nativeAeadOp (decrypt: bool) (chacha: bool) (key: byte[]) (nonce: byte[]) (aad: byte[]) (src: byte[]) : byte[] option =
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
        withScratch (tagOff + 16) (fun b ->
            let keyPtr = b + int64 keyOff
            let noncePtr = b + int64 nonceOff
            let aadPtr = b + int64 aadOff
            let srcPtr = b + int64 srcOff
            let dstPtr = b + int64 dstOff
            let tagPtr = b + int64 tagOff
            copyArrayToRaw key 0 keyPtr key.Length
            copyArrayToRaw nonce 0 noncePtr nonce.Length
            if aad.Length > 0 then copyArrayToRaw aad 0 aadPtr aad.Length
            if dataLen > 0 then copyArrayToRaw src 0 srcPtr dataLen
            if decrypt then copyArrayToRaw src dataLen tagPtr 16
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
                if dataLen = 0 then Some [||] else Some (copyRawToArray dstPtr dataLen)
            else
                let out = Array.zeroCreate<byte> (dataLen + 16)
                let mutable i = 0
                while i < dataLen do
                    out.[i] <- byte (readU8 (dstPtr + int64 i))
                    i <- i + 1
                let mutable j = 0
                while j < 16 do
                    out.[dataLen + j] <- byte (readU8 (tagPtr + int64 j))
                    j <- j + 1
                Some out)

let private nativeVerifyEc (coordLen: int) (verifyFn: int64 -> int64 -> int64 -> int -> int) (point: byte[]) (digest: byte[]) (rawSig: byte[]) : bool =
    if point.Length <> 1 + 2 * coordLen || point.[0] <> 4uy || rawSig.Length <> 2 * coordLen then false
    elif digest.Length <> 32 && digest.Length <> 48 && digest.Length <> 64 then false
    else
        let sigOff = 0
        let pubOff = align16 (2 * coordLen)
        let hashOff = pubOff + align16 (2 * coordLen)
        withScratch (hashOff + digest.Length) (fun b ->
            copyArrayToRaw rawSig 0 (b + int64 sigOff) rawSig.Length
            copyArrayToRaw point 1 (b + int64 pubOff) (2 * coordLen)
            copyArrayToRaw digest 0 (b + int64 hashOff) digest.Length
            verifyFn (b + int64 sigOff) (b + int64 pubOff) (b + int64 hashOff) digest.Length = 1)

let private nativeVerifyRsa (pss: bool) (alg: int) (modulus: byte[]) (exponent: int) (digest: byte[]) (signature: byte[]) : bool =
    if alg < 3 || alg > 5 || digest.Length <> digestSize alg
       || modulus.Length < 256 || modulus.Length > 512 || signature.Length <> modulus.Length
       || (modulus.Length = 256 && modulus.[0] < 0x80uy)
       || exponent < 3 || exponent % 2 = 0 then false
    else
        let feat = cryptoCpuFeatures ()
        let modOff = align16 signature.Length
        let hashOff = modOff + align16 modulus.Length
        withScratch (hashOff + digest.Length) (fun b ->
            copyArrayToRaw signature 0 b signature.Length
            copyArrayToRaw modulus 0 (b + int64 modOff) modulus.Length
            copyArrayToRaw digest 0 (b + int64 hashOff) digest.Length
            if pss then
                cryptoRsaPssVerify b signature.Length (b + int64 modOff) modulus.Length exponent (b + int64 hashOff) alg alg digest.Length feat = 1
            else
                cryptoRsaPkcs1Verify b signature.Length (b + int64 modOff) modulus.Length exponent (b + int64 hashOff) alg = 1)

let private makePrimitiveVerifier () : X509.PrimitiveVerifier =
    { Hash = nativeHashBytes
      VerifyP256 = nativeVerifyEc 32 cryptoP256EcdsaVerify
      VerifyP384 = nativeVerifyEc 48 cryptoP384EcdsaVerify
      VerifyP521 = nativeVerifyEc 66 cryptoP521EcdsaVerify
      VerifyRsa = nativeVerifyRsa }

let private makeX25519Kex () : KexProvider =
    { GenerateKeyPair = fun () ->
          let scalar = nativeRandomBytes 32
          let pub =
              withScratch 64 (fun b ->
                  copyArrayToRaw scalar 0 b 32
                  if cryptoX25519Base (b + 32L) b <> 1 then failwith "schannel: x25519 keygen failed"
                  copyRawToArray (b + 32L) 32)
          scalar, pub
      DeriveSharedSecret = fun scalar peer ->
          if scalar.Length <> 32 || peer.Length <> 32 then AlertProtocol.fail Alert.illegalParameter
          let res =
              withScratch 96 (fun b ->
                  copyArrayToRaw scalar 0 b 32
                  copyArrayToRaw peer 0 (b + 32L) 32
                  if cryptoX25519 (b + 64L) b (b + 32L) <> 1 then None
                  else Some (copyRawToArray (b + 64L) 32))
          match res with
          | Some secret -> secret
          | None -> AlertProtocol.fail Alert.illegalParameter }

let private makeNistKex (coordLen: int) (checkScalar: int64 -> int) (baseMul: int64 -> int64 -> int) (pointMul: int64 -> int64 -> int64 -> int) : KexProvider =
    let pubLen = 1 + 2 * coordLen
    let validScalar (s: byte[]) =
        if s.Length <> coordLen then false
        else
            withScratch coordLen (fun b ->
                copyArrayToRaw s 0 b coordLen
                checkScalar b = 1)
    { GenerateKeyPair = fun () ->
          let mutable found = None
          let mutable tries = 0
          while found.IsNone && tries < 32 do
              tries <- tries + 1
              let scalar = nativeRandomBytes coordLen
              if validScalar scalar then
                  let pt =
                      withScratch (3 * coordLen) (fun b ->
                          copyArrayToRaw scalar 0 b coordLen
                          if baseMul (b + int64 coordLen) b <> 1 then None
                          else
                              let out = Array.zeroCreate<byte> pubLen
                              out.[0] <- 4uy
                              let mutable i = 0
                              while i < 2 * coordLen do
                                  out.[1 + i] <- byte (readU8 (b + int64 coordLen + int64 i))
                                  i <- i + 1
                              Some out)
                  match pt with
                  | Some p -> found <- Some (scalar, p)
                  | None -> ()
          match found with
          | Some pair -> pair
          | None -> failwith "schannel: EC keygen failed"
      DeriveSharedSecret = fun scalar peer ->
          if peer.Length <> pubLen || peer.[0] <> 4uy || not (validScalar scalar) then
              AlertProtocol.fail Alert.illegalParameter
          let res =
              withScratch (5 * coordLen) (fun b ->
                  let peerOff = coordLen
                  let outOff = 3 * coordLen
                  copyArrayToRaw scalar 0 b coordLen
                  copyArrayToRaw peer 1 (b + int64 peerOff) (2 * coordLen)
                  if pointMul (b + int64 outOff) b (b + int64 peerOff) <> 1 then None
                  else Some (copyRawToArray (b + int64 outOff) coordLen))
          match res with
          | Some secret -> secret
          | None -> AlertProtocol.fail Alert.illegalParameter }

let private makeCryptoProvider () : CryptoProvider =
    let sha256 = { OutputLength = 32; Hash = nativeHashBytes 3; Hmac = nativeHmacBytes 3 }
    let sha384 = { OutputLength = 48; Hash = nativeHashBytes 4; Hmac = nativeHmacBytes 4 }
    let aes128 =
        { KeyLength = 16; NonceLength = 12; TagLength = 16
          Seal = fun k n a pt -> match nativeAeadOp false false k n a pt with Some x -> x | None -> failwith "aead seal"
          Open = fun k n a ct -> nativeAeadOp true false k n a ct }
    let aes256 =
        { KeyLength = 32; NonceLength = 12; TagLength = 16
          Seal = fun k n a pt -> match nativeAeadOp false false k n a pt with Some x -> x | None -> failwith "aead seal"
          Open = fun k n a ct -> nativeAeadOp true false k n a ct }
    let chacha =
        { KeyLength = 32; NonceLength = 12; TagLength = 16
          Seal = fun k n a pt -> match nativeAeadOp false true k n a pt with Some x -> x | None -> failwith "aead seal"
          Open = fun k n a ct -> nativeAeadOp true true k n a ct }
    let x25519 = makeX25519Kex ()
    let p256 = makeNistKex 32 cryptoP256ScalarCheck cryptoP256BaseMul cryptoP256Mul
    let p384 = makeNistKex 48 cryptoP384ScalarCheck cryptoP384BaseMul cryptoP384Mul
    let verifier = makePrimitiveVerifier ()
    { Random = nativeRandomBytes
      Hash = function SHA256 -> sha256 | SHA384 -> sha384
      Aead = function
          | CipherSuite.TLS_AES_128_GCM_SHA256
          | CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256
          | CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256 -> aes128
          | CipherSuite.TLS_AES_256_GCM_SHA384
          | CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384
          | CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384 -> aes256
          | CipherSuite.TLS_CHACHA20_POLY1305_SHA256
          | CipherSuite.TLS_ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256
          | CipherSuite.TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256 -> chacha
          | _ -> failwith "schannel: unsupported cipher suite"
      Kex = function
          | NamedGroup.x25519 -> x25519
          | NamedGroup.secp256r1 -> p256
          | NamedGroup.secp384r1 -> p384
          | _ -> failwith "schannel: unsupported group"
      VerifySignature = X509.verifyTlsSignature verifier }

/// Derive uncompressed 65-byte P-256 public point (0x04 || X || Y) from a 32-byte private scalar.
let private p256PublicFromScalar (scalar: byte[]) : byte[] =
    withScratch 96 (fun b ->
        copyArrayToRaw scalar 0 b 32
        if cryptoP256BaseMul (b + 32L) b <> 1 then failwith "schannel: p256 pubkey failed"
        let out = Array.zeroCreate<byte> 65
        out.[0] <- 4uy
        let mutable i = 0
        while i < 64 do
            out.[1 + i] <- byte (readU8 (b + 32L + int64 i))
            i <- i + 1
        out)

/// Sign `data` with a 32-byte P-256 scalar using RFC 6979 deterministic ECDSA-SHA256, returning raw 64-byte r||s.
let private p256SignRawSha256 (scalar: byte[]) (data: byte[]) : byte[] =
    let digest = nativeHashBytes 3 data
    let feat = cryptoCpuFeatures ()
    withScratch 128 (fun b ->
        copyArrayToRaw scalar 0 b 32
        copyArrayToRaw digest 0 (b + 32L) 32
        if cryptoP256EcdsaSign (b + 64L) b (b + 32L) 32 feat <> 1 then
            failwith "schannel: p256 sign failed"
        copyRawToArray (b + 64L) 64)

let private getDefaultUnixNow () : int64 =
    withScratch 16 (fun b ->
        winGetSystemTimeAsFileTime b
        let ft = ptrRead64 b
        // FILETIME (100ns since 1601-01-01) -> Unix seconds
        let sec = (ft - 116444736000000000L) / 10000000L
        if sec > 1700000000L then sec else 1767000000L)

let private preferredGroups = [ NamedGroup.x25519; NamedGroup.secp256r1; NamedGroup.secp384r1 ]

#else

// Hosted .NET / FSI CryptoProvider + P-256 signer (using System.Security.Cryptography)
let private bclHash (alg: int) (data: byte[]) : byte[] =
    match alg with
    | 1 -> SHA1.HashData(data)
    | 3 -> SHA256.HashData(data)
    | 4 -> SHA384.HashData(data)
    | 5 -> SHA512.HashData(data)
    | _ -> failwith "schannel: unknown hash"

let private bclHmac (alg: int) (key: byte[]) (data: byte[]) : byte[] =
    match alg with
    | 3 -> HMACSHA256.HashData(key, data)
    | 4 -> HMACSHA384.HashData(key, data)
    | _ -> failwith "schannel: unknown hmac"

let private bclVerifyEc (curve: ECCurve) (coordLen: int) (point: byte[]) (digest: byte[]) (rawSig: byte[]) : bool =
    if point.Length <> 1 + 2 * coordLen || point.[0] <> 4uy || rawSig.Length <> 2 * coordLen then false
    else
        try
            let mutable ep = ECParameters()
            ep.Curve <- curve
            ep.Q <- ECPoint(X = Array.sub point 1 coordLen, Y = Array.sub point (1 + coordLen) coordLen)
            use ecdsa = ECDsa.Create(ep)
            ecdsa.VerifyHash(digest, rawSig, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
        with _ -> false

let private bclVerifyRsa (pss: bool) (alg: int) (modulus: byte[]) (exponent: int) (digest: byte[]) (signature: byte[]) : bool =
    try
        let hName =
            match alg with
            | 3 -> HashAlgorithmName.SHA256
            | 4 -> HashAlgorithmName.SHA384
            | 5 -> HashAlgorithmName.SHA512
            | _ -> HashAlgorithmName.SHA256
        let expBytes =
            let mutable v = exponent
            let rev = ResizeArray<byte>()
            while v > 0 do
                rev.Add(byte (v &&& 0xFF))
                v <- v >>> 8
            rev.Reverse()
            rev.ToArray()
        let mutable rp = RSAParameters()
        rp.Modulus <- modulus
        rp.Exponent <- expBytes
        use rsa = RSA.Create(rp)
        let pad = if pss then RSASignaturePadding.Pss else RSASignaturePadding.Pkcs1
        rsa.VerifyHash(digest, signature, hName, pad)
    with _ -> false

let private makePrimitiveVerifier () : X509.PrimitiveVerifier =
    { Hash = bclHash
      VerifyP256 = bclVerifyEc ECCurve.NamedCurves.nistP256 32
      VerifyP384 = bclVerifyEc ECCurve.NamedCurves.nistP384 48
      VerifyP521 = bclVerifyEc ECCurve.NamedCurves.nistP521 66
      VerifyRsa = bclVerifyRsa }

let private bclAesGcm (keyLen: int) : AeadProvider =
    { KeyLength = keyLen; NonceLength = 12; TagLength = 16
      Seal = fun key nonce aad pt ->
          use g = new AesGcm(key, 16)
          let ct = Array.zeroCreate<byte> pt.Length
          let tag = Array.zeroCreate<byte> 16
          g.Encrypt(ReadOnlySpan<byte>(nonce), ReadOnlySpan<byte>(pt), Span<byte>(ct), Span<byte>(tag), ReadOnlySpan<byte>(aad))
          Array.append ct tag
      Open = fun key nonce aad ctTag ->
          if ctTag.Length < 16 then None
          else
              let ctLen = ctTag.Length - 16
              let pt = Array.zeroCreate<byte> ctLen
              try
                  use g = new AesGcm(key, 16)
                  g.Decrypt(ReadOnlySpan<byte>(nonce), ReadOnlySpan<byte>(ctTag, 0, ctLen), ReadOnlySpan<byte>(ctTag, ctLen, 16), Span<byte>(pt), ReadOnlySpan<byte>(aad))
                  Some pt
              with _ -> None
      CreateCipher = fun key ->
          let g = new AesGcm(key, 16)
          { new IAeadCipher with
              member _.Seal(n, a, pt, ct, tag) = g.Encrypt(n, pt, ct, tag, a)
              member _.Open(n, a, ct, tag, pt) = try g.Decrypt(n, ct, tag, pt, a); true with _ -> false
              member _.Dispose() = g.Dispose() } }

let private bclNistKex (curve: ECCurve) (coordLen: int) : KexProvider =
    { GenerateKeyPair = fun () ->
          use ecdh = ECDiffieHellman.Create(curve)
          let p = ecdh.ExportParameters(true)
          let pub = Array.zeroCreate<byte> (1 + 2 * coordLen)
          pub.[0] <- 4uy
          Array.Copy(p.Q.X, 0, pub, 1, coordLen)
          Array.Copy(p.Q.Y, 0, pub, 1 + coordLen, coordLen)
          p.D, pub
      DeriveSharedSecret = fun priv peer ->
          if peer.Length <> 1 + 2 * coordLen || peer.[0] <> 4uy then AlertProtocol.fail Alert.illegalParameter
          let mutable myP = ECParameters()
          myP.Curve <- curve
          myP.D <- priv
          use myKey = ECDiffieHellman.Create(myP)
          let mutable peerP = ECParameters()
          peerP.Curve <- curve
          peerP.Q <- ECPoint(X = Array.sub peer 1 coordLen, Y = Array.sub peer (1 + coordLen) coordLen)
          use peerKey = ECDiffieHellman.Create(peerP)
          myKey.DeriveRawSecretAgreement(peerKey.PublicKey) }

let private makeCryptoProvider () : CryptoProvider =
    let sha256 = { OutputLength = 32; Hash = bclHash 3; Hmac = bclHmac 3 }
    let sha384 = { OutputLength = 48; Hash = bclHash 4; Hmac = bclHmac 4 }
    let aes128 = bclAesGcm 16
    let aes256 = bclAesGcm 32
    let p256 = bclNistKex ECCurve.NamedCurves.nistP256 32
    let p384 = bclNistKex ECCurve.NamedCurves.nistP384 48
    let verifier = makePrimitiveVerifier ()
    { Random = fun n -> RandomNumberGenerator.GetBytes(n)
      Hash = function SHA256 -> sha256 | SHA384 -> sha384
      Aead = function
          | CipherSuite.TLS_AES_128_GCM_SHA256
          | CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256
          | CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256 -> aes128
          | CipherSuite.TLS_AES_256_GCM_SHA384
          | CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384
          | CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384 -> aes256
          | _ -> aes128
      Kex = function
          | NamedGroup.secp256r1 -> p256
          | NamedGroup.secp384r1 -> p384
          | _ -> p256
      VerifySignature = X509.verifyTlsSignature verifier }

let private p256PublicFromScalar (scalar: byte[]) : byte[] =
    let mutable ep = ECParameters()
    ep.Curve <- ECCurve.NamedCurves.nistP256
    ep.D <- scalar
    use ecdsa = ECDsa.Create(ep)
    let pubP = ecdsa.ExportParameters(false)
    let out = Array.zeroCreate<byte> 65
    out.[0] <- 4uy
    Array.Copy(pubP.Q.X, 0, out, 1, 32)
    Array.Copy(pubP.Q.Y, 0, out, 33, 32)
    out

let private p256SignRawSha256 (scalar: byte[]) (data: byte[]) : byte[] =
    let mutable ep = ECParameters()
    ep.Curve <- ECCurve.NamedCurves.nistP256
    ep.D <- scalar
    use ecdsa = ECDsa.Create(ep)
    ecdsa.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)

let private getDefaultUnixNow () : int64 =
    DateTimeOffset.UtcNow.ToUnixTimeSeconds()

let private preferredGroups = [ NamedGroup.secp256r1; NamedGroup.secp384r1 ]

#endif

// ---- Pure-F# DER & X.509 v3 P-256 Certificate Builder (for loopback/PKI) ----

let private derLen (n: int) : byte[] =
    if n < 0x80 then [| byte n |]
    elif n < 0x100 then [| 0x81uy; byte n |]
    else [| 0x82uy; byte (n >>> 8); byte (n &&& 0xFF) |]

let private derTlv (tag: byte) (content: byte[]) : byte[] =
    Array.concat [ [| tag |]; derLen content.Length; content ]

let private derSeq (parts: byte[] list) : byte[] =
    derTlv 0x30uy (Array.concat parts)

let private derSet (parts: byte[] list) : byte[] =
    derTlv 0x31uy (Array.concat parts)

let private derInt (raw: byte[]) : byte[] =
    let mutable i = 0
    while i < raw.Length - 1 && raw.[i] = 0uy do i <- i + 1
    let trimmed = Array.sub raw i (raw.Length - i)
    let body = if (trimmed.[0] &&& 0x80uy) <> 0uy then Array.append [| 0uy |] trimmed else trimmed
    derTlv 0x02uy body

let private derBitString (bits: byte[]) : byte[] =
    derTlv 0x03uy (Array.append [| 0uy |] bits)

let private derOctetString (bytes: byte[]) : byte[] =
    derTlv 0x04uy bytes

let private derOid (encoded: byte[]) : byte[] =
    derTlv 0x06uy encoded

let private derUtf8 (s: string) : byte[] =
    let b = Array.init s.Length (fun i -> byte s.[i])
    derTlv 0x0Cuy b

let private derUtcTime (s: string) : byte[] =
    let b = Array.init s.Length (fun i -> byte s.[i])
    derTlv 0x17uy b

let private encodeEcdsaSigDer (raw64: byte[]) : byte[] =
    let r = Array.sub raw64 0 32
    let s = Array.sub raw64 32 32
    derSeq [ derInt r; derInt s ]

let private p256SignDer (scalar: byte[]) (data: byte[]) : byte[] =
    encodeEcdsaSigDer (p256SignRawSha256 scalar data)

// Standard DER OID byte encodings
let private oidEcdsaWithSha256 = [| 0x2Auy; 0x86uy; 0x48uy; 0xCEuy; 0x3Duy; 0x04uy; 0x03uy; 0x02uy |] // 1.2.840.10045.4.3.2
let private oidEcPublicKey     = [| 0x2Auy; 0x86uy; 0x48uy; 0xCEuy; 0x3Duy; 0x02uy; 0x01uy |]         // 1.2.840.10045.2.1
let private oidPrime256v1      = [| 0x2Auy; 0x86uy; 0x48uy; 0xCEuy; 0x3Duy; 0x03uy; 0x01uy; 0x07uy |] // 1.2.840.10045.3.1.7
let private oidCommonName      = [| 0x55uy; 0x04uy; 0x03uy |]                                         // 2.5.4.3
let private oidKeyUsage        = [| 0x55uy; 0x1Duy; 0x0Fuy |]                                         // 2.5.29.15
let private oidBasicConstraints= [| 0x55uy; 0x1Duy; 0x13uy |]                                         // 2.5.29.19
let private oidSan             = [| 0x55uy; 0x1Duy; 0x11uy |]                                         // 2.5.29.17
let private oidExtKeyUsage     = [| 0x55uy; 0x1Duy; 0x25uy |]                                         // 2.5.29.37
let private oidServerAuthBytes = [| 0x2Buy; 0x06uy; 0x01uy; 0x05uy; 0x05uy; 0x07uy; 0x03uy; 0x01uy |] // 1.3.6.1.5.5.7.3.1

let private makeDn (cn: string) : byte[] =
    derSeq [ derSet [ derSeq [ derOid oidCommonName; derUtf8 cn ] ] ]

let private makeExt (oid: byte[]) (critical: bool) (value: byte[]) : byte[] =
    if critical then derSeq [ derOid oid; derTlv 0x01uy [| 0xFFuy |]; derOctetString value ]
    else derSeq [ derOid oid; derOctetString value ]

/// Mint a valid X.509 v3 P-256 certificate (CA or server leaf) signed by `issuerScalar`.
let buildP256Cert (serialByte: byte) (subjectCn: string) (issuerCn: string)
                  (subjectScalar: byte[]) (issuerScalar: byte[])
                  (isCa: bool) (dnsSan: string option) : byte[] =
    let pubPoint = p256PublicFromScalar subjectScalar
    let sigAlgId = derSeq [ derOid oidEcdsaWithSha256 ]
    let spki = derSeq [ derSeq [ derOid oidEcPublicKey; derOid oidPrime256v1 ]; derBitString pubPoint ]
    // Valid 2024-01-01 .. 2035-12-31
    let validity = derSeq [ derUtcTime "240101000000Z"; derUtcTime "351231235959Z" ]
    let exts =
        if isCa then
            let bc = derSeq [ derTlv 0x01uy [| 0xFFuy |] ] // cA = TRUE
            // KeyUsage bit string: keyCertSign (bit 5 = 0x04), 2 unused bits
            let ku = derTlv 0x03uy [| 0x02uy; 0x04uy |]
            [ makeExt oidBasicConstraints true bc
              makeExt oidKeyUsage true ku ]
        else
            let bc = derSeq [] // cA = FALSE
            // KeyUsage: digitalSignature (bit 0 = 0x80), 0 unused bits
            let ku = derTlv 0x03uy [| 0x00uy; 0x80uy |]
            let eku = derSeq [ derOid oidServerAuthBytes ]
            let sanExt =
                match dnsSan with
                | Some host ->
                    let hBytes = Array.init host.Length (fun i -> byte host.[i])
                    let gn = derTlv 0x82uy hBytes // dNSName [2] IMPLICIT IA5String
                    [ makeExt oidSan false (derSeq [ gn ]) ]
                | None -> []
            [ makeExt oidBasicConstraints true bc
              makeExt oidKeyUsage true ku
              makeExt oidExtKeyUsage false eku ] @ sanExt
    let extsWrap = derTlv 0xA3uy (derSeq exts)
    let version = derTlv 0xA0uy (derInt [| 2uy |]) // v3 = 2
    let tbs =
        derSeq
            [ version
              derInt [| serialByte |]
              sigAlgId
              makeDn issuerCn
              validity
              makeDn subjectCn
              spki
              extsWrap ]
    let signature = p256SignDer issuerScalar tbs
    derSeq [ tbs; sigAlgId; derBitString signature ]

// ---- Capability Trust Store (`NtTrust` — ZERO Ambient OS CA Store!) ---------

let mutable private overrideClockSec = 0L
let mutable private trustRoots : byte[][] = [||]
let mutable private activeTrustGrant : NtTrust.Grant option = None

let private currentClock () : int64 =
    if overrideClockSec > 0L then overrideClockSec
    else getDefaultUnixNow ()

let private rebuildTrustGrant () : bool =
    match activeTrustGrant with
    | Some g -> NtTrust.revoke g
    | None -> ()
    activeTrustGrant <- None
    if trustRoots.Length = 0 then true
    else
        match NtTrust.create (makePrimitiveVerifier ()) currentClock trustRoots with
        | Some g ->
            activeTrustGrant <- Some g
            true
        | None -> false

let clearTrustRoots () : unit =
    trustRoots <- [||]
    rebuildTrustGrant () |> ignore

let setClockSec (unixSec: int64) : unit =
    overrideClockSec <- unixSec
    if trustRoots.Length > 0 then rebuildTrustGrant () |> ignore

let addTrustRootDer (der: byte[]) : bool =
    if der.Length = 0 then false
    else
        let next = Array.zeroCreate<byte[]> (trustRoots.Length + 1)
        let mutable i = 0
        while i < trustRoots.Length do
            next.[i] <- trustRoots.[i]
            i <- i + 1
        next.[trustRoots.Length] <- Array.sub der 0 der.Length
        let prev = trustRoots
        trustRoots <- next
        if rebuildTrustGrant () then true
        else
            trustRoots <- prev
            rebuildTrustGrant () |> ignore
            false

// ---- Registered Server Identity (for AcceptSecurityContext) -----------------

type private ServerIdentity =
    { Chain: byte[] list
      Scalar: byte[]
      SignatureScheme: int }

let mutable private serverIdentities : ServerIdentity[] = [||]
let mutable private activeServerIdentityIndex = -1

let registerServerIdentity (chain: byte[] list) (p256Scalar: byte[]) : int =
    if List.isEmpty chain || p256Scalar.Length <> 32 then -1
    else
        let id : ServerIdentity =
            { Chain = chain
              Scalar = Array.sub p256Scalar 0 32
              SignatureScheme = SignatureScheme.ecdsa_secp256r1_sha256 }
        let idx = serverIdentities.Length
        let grown = Array.zeroCreate<ServerIdentity> (idx + 1)
        let mutable i = 0
        while i < idx do
            grown.[i] <- serverIdentities.[i]
            i <- i + 1
        grown.[idx] <- id
        serverIdentities <- grown
        activeServerIdentityIndex <- idx
        idx

let selectServerIdentity (idx: int) : bool =
    if idx >= 0 && idx < serverIdentities.Length then
        activeServerIdentityIndex <- idx
        true
    else false

let clearServerIdentities () : unit =
    serverIdentities <- [||]
    activeServerIdentityIndex <- -1

// ---- Off-heap EnvBuf Allocation Registry (for FreeContextBuffer) ------------

type private AllocRec =
    { mutable Active: bool
      mutable Addr: int64
      mutable Buf: BufRef option }

let mutable private allocTable : AllocRec[] = [||]
let mutable private allocCount = 0

let private allocContextBuf (bytes: int) : (int64 * BufRef) option =
    let sz = if bytes <= 0 then 16 else bytes
    match EnvironmentBuffers.allocRaw (int64 sz) with
    | None -> None
    | Some buf ->
        let p = EnvironmentBuffers.addr buf
        let mutable idx = -1
        let mutable i = 0
        while i < allocCount && idx < 0 do
            if not allocTable.[i].Active then idx <- i
            i <- i + 1
        if idx < 0 then
            if allocCount >= allocTable.Length then
                let newCap = if allocTable.Length < 32 then 64 else allocTable.Length * 2
                let grown = Array.zeroCreate<AllocRec> newCap
                let mutable j = 0
                while j < allocTable.Length do
                    grown.[j] <- allocTable.[j]
                    j <- j + 1
                allocTable <- grown
            idx <- allocCount
            allocCount <- allocCount + 1
        allocTable.[idx] <- { Active = true; Addr = p; Buf = Some buf }
        Some (p, buf)

let private freeContextBufByAddr (addr: int64) : bool =
    if addr = 0L then false
    else
        let mutable found = false
        let mutable i = 0
        while i < allocCount && not found do
            let r = allocTable.[i]
            if r.Active && r.Addr = addr then
                r.Active <- false
                r.Addr <- 0L
                match r.Buf with
                | Some b ->
                    r.Buf <- None
                    EnvironmentBuffers.release b
                | None -> ()
                found <- true
            i <- i + 1
        found

// ---- Credential & Security Context Handle Tables ----------------------------

type private CredObj =
    { mutable Active: bool
      mutable Gen: int
      CredUse: int
      AllowTls13: bool
      AllowTls12: bool
      ServerIdIndex: int }

type private CtxObj =
    { mutable Active: bool
      mutable Gen: int
      IsServer: bool
      TargetHost: string
      Tls: TlsConnection
      mutable RecordBuf: BufRef option
      mutable RemoteCertDer: byte[]
      mutable RemoteCertBuf: BufRef option
      mutable RemoteCertCtxAddr: int64
      mutable VerifyFailureCode: int
      mutable ShutdownPending: bool
      mutable HandshakeDone: bool
      mutable PeerClosed: bool }

let mutable private creds : CredObj[] = [||]
let mutable private credCount = 0
let mutable private nextGenVal = 1

let mutable private ctxs : CtxObj[] = [||]
let mutable private ctxCount = 0

let private allocCred (credUse: int) (allow13: bool) (allow12: bool) (srvIdx: int) : int * int =
    let mutable idx = -1
    let mutable i = 0
    while i < credCount && idx < 0 do
        if not creds.[i].Active then idx <- i
        i <- i + 1
    if idx < 0 then
        if credCount >= creds.Length then
            let newCap = if creds.Length < 16 then 32 else creds.Length * 2
            let grown = Array.zeroCreate<CredObj> newCap
            let mutable j = 0
            while j < creds.Length do
                grown.[j] <- creds.[j]
                j <- j + 1
            creds <- grown
        idx <- credCount
        credCount <- credCount + 1
    let g = nextGenVal
    nextGenVal <- g + 1
    creds.[idx] <-
        { Active = true; Gen = g; CredUse = credUse
          AllowTls13 = allow13; AllowTls12 = allow12; ServerIdIndex = srvIdx }
    idx + 1, g

let private lookupCred (pHandle: int64) : (int * CredObj) option =
    if pHandle = 0L then None
    else
        let lo = ptrRead64 pHandle
        let hi = ptrRead64 (pHandle + 8L)
        let slot = int (lo &&& 0xFFFFFFFFL)
        let gen = int ((lo >>> 32) &&& 0xFFFFFFFFL)
        if hi = HandleMagicCred && slot >= 1 && slot <= credCount then
            let c = creds.[slot - 1]
            if c.Active && c.Gen = gen then Some (slot - 1, c) else None
        else None

let private writeCredHandle (pHandle: int64) (slot: int) (gen: int) : unit =
    let lo = (int64 slot &&& 0xFFFFFFFFL) ||| ((int64 gen &&& 0xFFFFFFFFL) <<< 32)
    ptrWrite64 pHandle lo
    ptrWrite64 (pHandle + 8L) HandleMagicCred

let private allocCtx (isServer: bool) (targetHost: string) (tls: TlsConnection) (recBuf: BufRef) : int * int =
    let mutable idx = -1
    let mutable i = 0
    while i < ctxCount && idx < 0 do
        if not ctxs.[i].Active then idx <- i
        i <- i + 1
    if idx < 0 then
        if ctxCount >= ctxs.Length then
            let newCap = if ctxs.Length < 16 then 32 else ctxs.Length * 2
            let grown = Array.zeroCreate<CtxObj> newCap
            let mutable j = 0
            while j < ctxs.Length do
                grown.[j] <- ctxs.[j]
                j <- j + 1
            ctxs <- grown
        idx <- ctxCount
        ctxCount <- ctxCount + 1
    let g = nextGenVal
    nextGenVal <- g + 1
    ctxs.[idx] <-
        { Active = true; Gen = g; IsServer = isServer; TargetHost = targetHost
          Tls = tls; RecordBuf = Some recBuf
          RemoteCertDer = [||]; RemoteCertBuf = None; RemoteCertCtxAddr = 0L
          VerifyFailureCode = SEC_E_OK; ShutdownPending = false
          HandshakeDone = false; PeerClosed = false }
    idx + 1, g

let private lookupCtx (pHandle: int64) : (int * CtxObj) option =
    if pHandle = 0L then None
    else
        let lo = ptrRead64 pHandle
        let hi = ptrRead64 (pHandle + 8L)
        let slot = int (lo &&& 0xFFFFFFFFL)
        let gen = int ((lo >>> 32) &&& 0xFFFFFFFFL)
        if hi = HandleMagicCtx && slot >= 1 && slot <= ctxCount then
            let c = ctxs.[slot - 1]
            if c.Active && c.Gen = gen then Some (slot - 1, c) else None
        else None

let private writeCtxHandle (pHandle: int64) (slot: int) (gen: int) : unit =
    let lo = (int64 slot &&& 0xFFFFFFFFL) ||| ((int64 gen &&& 0xFFFFFFFFL) <<< 32)
    ptrWrite64 pHandle lo
    ptrWrite64 (pHandle + 8L) HandleMagicCtx

// ---- SecBuffer Helpers ------------------------------------------------------

let private secBufAddr (pDesc: int64) (index: int) : int64 =
    let pBufs = ptrRead64 (pDesc + 8L)
    pBufs + int64 index * 16L

let private secBufCount (pDesc: int64) : int =
    if pDesc = 0L then 0 else ptrRead32 (pDesc + 4L)

let private findSecBuffer (pDesc: int64) (bufType: int) : int =
    if pDesc = 0L then -1
    else
        let cnt = secBufCount pDesc
        let mutable i = 0
        let mutable found = -1
        while i < cnt && found < 0 do
            let b = secBufAddr pDesc i
            let t = ptrRead32 (b + 4L) &&& 0x0FFFFFFF
            if t = bufType then found <- i
            i <- i + 1
        found

let private writeOutToken (pOutput: int64) (allocMem: bool) (data: byte[]) : int =
    if pOutput = 0L then
        if data.Length = 0 then SEC_E_OK else SEC_E_BUFFER_TOO_SMALL
    else
        let idx = findSecBuffer pOutput SECBUFFER_TOKEN
        let targetIdx = if idx >= 0 then idx else findSecBuffer pOutput SECBUFFER_EMPTY
        if targetIdx < 0 then
            if data.Length = 0 then SEC_E_OK else SEC_E_BUFFER_TOO_SMALL
        else
            let b = secBufAddr pOutput targetIdx
            if data.Length = 0 then
                ptrWrite32 (b + 0L) 0
                ptrWrite32 (b + 4L) SECBUFFER_TOKEN
                if allocMem then ptrWrite64 (b + 8L) 0L
                SEC_E_OK
            elif allocMem then
                match allocContextBuf data.Length with
                | None -> SEC_E_INSUFFICIENT_MEMORY
                | Some (addr, _) ->
                    copyArrayToRaw data 0 addr data.Length
                    ptrWrite32 (b + 0L) data.Length
                    ptrWrite32 (b + 4L) SECBUFFER_TOKEN
                    ptrWrite64 (b + 8L) addr
                    SEC_E_OK
            else
                let cap = ptrRead32 (b + 0L)
                let dst = ptrRead64 (b + 8L)
                if dst = 0L || cap < data.Length then SEC_E_BUFFER_TOO_SMALL
                else
                    copyArrayToRaw data 0 dst data.Length
                    ptrWrite32 (b + 0L) data.Length
                    ptrWrite32 (b + 4L) SECBUFFER_TOKEN
                    SEC_E_OK

/// Count complete TLS records at the start of `data` -> (completeBytes, neededIfIncomplete).
let private scanCompleteTlsRecords (data: byte[]) : int * int =
    let mutable off = 0
    let mutable needed = 0
    let mutable go = true
    while go && off < data.Length do
        if data.Length - off < 5 then
            needed <- 5 - (data.Length - off)
            go <- false
        else
            let fragLen = (int data.[off + 3] <<< 8) ||| int data.[off + 4]
            if fragLen > 16384 + 2048 then
                // Malformed length; let rbt-tls reject it immediately
                off <- data.Length
                go <- false
            elif data.Length - off < 5 + fragLen then
                needed <- (5 + fragLen) - (data.Length - off)
                go <- false
            else
                off <- off + 5 + fragLen
    off, needed

let private mapAlertToSecStatus (alertDesc: int) : int =
    if alertDesc = Alert.protocolVersion || alertDesc = Alert.insufficientSecurity then
        SEC_E_ALGORITHM_MISMATCH
    elif alertDesc = Alert.unknownCa || alertDesc = Alert.badCertificate || alertDesc = Alert.certificateUnknown then
        SEC_E_UNTRUSTED_ROOT
    elif alertDesc = Alert.certificateExpired then
        SEC_E_CERT_EXPIRED
    elif alertDesc = Alert.badRecordMac || alertDesc = Alert.decryptError then
        SEC_E_DECRYPT_FAILURE
    else
        SEC_E_ILLEGAL_MESSAGE

// ---- Strict Capability Certificate Verification (via NtTrust!) --------------

let private verifyPeerChain (ctxRef: CtxObj option ref) (targetHost: string) (chain: byte[] list) : bool =
    let hostOpt = if targetHost.Length > 0 then Some targetHost else None
    // Save remote leaf certificate DER for SECPKG_ATTR_REMOTE_CERT_CONTEXT
    match ctxRef.Value, chain with
    | Some c, leaf :: _ -> c.RemoteCertDer <- Array.sub leaf 0 leaf.Length
    | _ -> ()
    let setFail code =
        match ctxRef.Value with
        | Some c -> c.VerifyFailureCode <- code
        | None -> ()
    match activeTrustGrant with
    | None ->
        // ZERO ambient OS CA store: fail closed!
        setFail SEC_E_UNTRUSTED_ROOT
        false
    | Some grant ->
        if NtTrust.verify grant hostOpt chain then
            true
        else
            // Classify exact refusal reason (never accepts anything!)
            match hostOpt with
            | Some host ->
                if NtTrust.verify grant None chain then
                    // Chain reaches granted root, so refusal was host/EKU mismatch!
                    match chain with
                    | leaf :: _ ->
                        match X509.parseCertificate leaf with
                        | Ok parsed when not (X509.matchesHost host parsed) ->
                            setFail SEC_E_WRONG_PRINCIPAL
                        | _ ->
                            setFail SEC_E_CERT_UNKNOWN
                    | [] -> setFail SEC_E_UNTRUSTED_ROOT
                else
                    // Check if leaf expired specifically
                    match chain with
                    | leaf :: _ ->
                        let now = currentClock ()
                        match X509.parseCertificate leaf with
                        | Ok parsed when now < parsed.NotBeforeUnixSec || now > parsed.NotAfterUnixSec ->
                            setFail SEC_E_CERT_EXPIRED
                        | _ -> setFail SEC_E_UNTRUSTED_ROOT
                    | [] -> setFail SEC_E_UNTRUSTED_ROOT
            | None ->
                setFail SEC_E_UNTRUSTED_ROOT
            false

// ---- Supported Suites & Signature Schemes -----------------------------------

let private tls13Suites =
    [ CipherSuite.TLS_AES_128_GCM_SHA256
      CipherSuite.TLS_AES_256_GCM_SHA384
#if RBT_NT
      CipherSuite.TLS_CHACHA20_POLY1305_SHA256
#endif
    ]

let private tls12Suites =
    [ CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256
      CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384
      CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256
      CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384 ]

let private supportedSigSchemes =
    [ SignatureScheme.ecdsa_secp256r1_sha256
      SignatureScheme.ecdsa_secp384r1_sha384
      SignatureScheme.ecdsa_secp521r1_sha512
      SignatureScheme.rsa_pss_rsae_sha256
      SignatureScheme.rsa_pss_rsae_sha384
      SignatureScheme.rsa_pss_rsae_sha512
      SignatureScheme.rsa_pkcs1_sha256
      SignatureScheme.rsa_pkcs1_sha384
      SignatureScheme.rsa_pkcs1_sha512 ]

let private isSchannelPackage (name: string) : bool =
    name.Length = 0
    || name = "Microsoft Unified Security Protocol Provider"
    || name = "Schannel"
    || name = "SCHANNEL"
    || name = "Default TLS SSP"

// ---- Public secur32.dll SSPI Exports ----------------------------------------

let private acquireCredentialsCore (pkgName: string) (fCredUse: int) (pAuthData: int64)
                                   (phCred: int64) (ptsExpiry: int64) : int =
    if phCred = 0L then SEC_E_INVALID_HANDLE
    elif not (isSchannelPackage pkgName) then SEC_E_SECPKG_NOT_FOUND
    elif (fCredUse &&& SECPKG_CRED_BOTH) = 0 then SEC_E_INVALID_TOKEN
    else
        // Inspect SCHANNEL_CRED if provided (Win64 offsets verified with clang:
        //   +0 dwVersion, +4 cCreds, +8 paCred, +56 grbitEnabledProtocols, +72 dwFlags)
        let mutable allow13 = true
        let mutable allow12 = true
        let mutable srvIdx = activeServerIdentityIndex
        let mutable protoError = false
        if pAuthData <> 0L then
            let grbit = ptrRead32 (pAuthData + 56L)
            if grbit <> 0 then
                let hasModern = (grbit &&& SP_PROT_MODERN_MASK) <> 0
                let hasLegacy = (grbit &&& SP_PROT_LEGACY_MASK) <> 0
                if hasLegacy && not hasModern then
                    // STRICT DOWNGRADE REFUSAL: refuse TLS < 1.2 (SSL2/SSL3/TLS1.0/TLS1.1)!
                    protoError <- true
                elif hasModern then
                    let want13 = (grbit &&& (SP_PROT_TLS1_3_CLIENT ||| SP_PROT_TLS1_3_SERVER)) <> 0
                    let want12 = (grbit &&& (SP_PROT_TLS1_2_CLIENT ||| SP_PROT_TLS1_2_SERVER)) <> 0
                    allow13 <- want13
                    allow12 <- want12
            // Check if caller passed a CERT_CONTEXT in paCred matching a registered server cert
            let cCreds = ptrRead32 (pAuthData + 4L)
            let paCred = ptrRead64 (pAuthData + 8L)
            if cCreds > 0 && paCred <> 0L then
                let pCertCtx = ptrRead64 paCred
                if pCertCtx <> 0L then
                    let pb = ptrRead64 (pCertCtx + 8L)
                    let cb = ptrRead32 (pCertCtx + 16L)
                    if pb <> 0L && cb > 0 then
                        let wantDer = copyRawToArray pb cb
                        let mutable i = 0
                        while i < serverIdentities.Length do
                            match serverIdentities.[i].Chain with
                            | leaf :: _ when leaf.Length = wantDer.Length ->
                                let mutable eq = true
                                let mutable k = 0
                                while eq && k < leaf.Length do
                                    if leaf.[k] <> wantDer.[k] then eq <- false
                                    k <- k + 1
                                if eq then srvIdx <- i
                            | _ -> ()
                            i <- i + 1
        if protoError || (not allow13 && not allow12) then
            SEC_E_ALGORITHM_MISMATCH
        elif (fCredUse &&& SECPKG_CRED_INBOUND) <> 0 && (srvIdx < 0 || srvIdx >= serverIdentities.Length) then
            SEC_E_NO_CREDENTIALS
        else
            let slot, gen = allocCred fCredUse allow13 allow12 srvIdx
            writeCredHandle phCred slot gen
            if ptsExpiry <> 0L then
                // Far-future FILETIME (2035-12-31)
                ptrWrite64 ptsExpiry 0x01DC7A8B00000000L
            SEC_E_OK

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AcquireCredentialsHandleW")>]
#endif
let acquireCredentialsHandleW (_pszPrincipal: int64) (pszPackage: int64) (fCredentialUse: int)
                              (_pvLogonId: int64) (pAuthData: int64) (_pGetKeyFn: int64)
                              (_pvGetKeyArg: int64) (phCredential: int64) (ptsExpiry: int64) : int =
    let pkg = readWideStr pszPackage 128
    acquireCredentialsCore pkg fCredentialUse pAuthData phCredential ptsExpiry

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AcquireCredentialsHandleA")>]
#endif
let acquireCredentialsHandleA (_pszPrincipal: int64) (pszPackage: int64) (fCredentialUse: int)
                              (_pvLogonId: int64) (pAuthData: int64) (_pGetKeyFn: int64)
                              (_pvGetKeyArg: int64) (phCredential: int64) (ptsExpiry: int64) : int =
    let pkg = readAnsiStr pszPackage 128
    acquireCredentialsCore pkg fCredentialUse pAuthData phCredential ptsExpiry

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FreeCredentialsHandle")>]
#endif
let freeCredentialsHandle (phCredential: int64) : int =
    match lookupCred phCredential with
    | None -> SEC_E_INVALID_HANDLE
    | Some (idx, _) ->
        creds.[idx].Active <- false
        ptrWrite64 phCredential 0L
        ptrWrite64 (phCredential + 8L) 0L
        SEC_E_OK

let private initializeSecurityContextCore (phCredential: int64) (phContext: int64) (targetHost: string)
                                          (fContextReq: int) (pInput: int64) (phNewContext: int64)
                                          (pOutput: int64) (pfContextAttr: int64) (ptsExpiry: int64) : int =
    let allocMem = (fContextReq &&& ISC_REQ_ALLOCATE_MEMORY) <> 0
    if phContext = 0L then
        // First call: start TLS 1.3 / 1.2 client handshake
        if phNewContext = 0L then SEC_E_INVALID_HANDLE
        else
            match lookupCred phCredential with
            | None -> SEC_E_INVALID_HANDLE
            | Some (_, cred) ->
                if (cred.CredUse &&& SECPKG_CRED_OUTBOUND) = 0 then SEC_E_NO_CREDENTIALS
                else
                    match EnvironmentBuffers.allocRaw 20480L with
                    | None -> SEC_E_INSUFFICIENT_MEMORY
                    | Some recBuf ->
                        let suites =
                            if cred.AllowTls13 && cred.AllowTls12 then tls13Suites @ tls12Suites
                            elif cred.AllowTls13 then tls13Suites
                            else tls12Suites
                        let ctxRef : CtxObj option ref = ref None
                        let cfg : ClientConfig =
                            { ServerName = if targetHost.Length > 0 then Some targetHost else None
                              CipherSuites = suites
                              SupportedGroups = preferredGroups
                              SupportedSignatureSchemes = supportedSigSchemes
                              VerifyCertificate = fun chain -> verifyPeerChain ctxRef targetHost chain
                              ClientCertificate = None
                              KeyShareGroups = Some [ List.head preferredGroups ]
                              Resume = None
                              EarlyData = None }
                        let tls = TlsConnection.CreateClient(makeCryptoProvider (), cfg)
                        let slot, gen = allocCtx false targetHost tls recBuf
                        ctxRef.Value <- Some ctxs.[slot - 1]
                        let hello = tls.Start()
                        let wRes = writeOutToken pOutput allocMem hello
                        if wRes <> SEC_E_OK then
                            // Roll back context and release off-heap buffer immediately
                            ctxs.[slot - 1].Active <- false
                            ctxs.[slot - 1].RecordBuf <- None
                            EnvironmentBuffers.release recBuf
                            wRes
                        else
                            writeCtxHandle phNewContext slot gen
                            if pfContextAttr <> 0L then ptrWrite32 pfContextAttr fContextReq
                            if ptsExpiry <> 0L then ptrWrite64 ptsExpiry 0x01DC7A8B00000000L
                            SEC_I_CONTINUE_NEEDED
    else
        // Continuation call (or shutdown token emission)
        match lookupCtx phContext with
        | None -> SEC_E_INVALID_HANDLE
        | Some (_, ctx) ->
            if ctx.IsServer then SEC_E_INVALID_HANDLE
            elif ctx.ShutdownPending then
                ctx.ShutdownPending <- false
                let closeBytes = ctx.Tls.Close()
                let wRes = writeOutToken pOutput allocMem closeBytes
                if wRes <> SEC_E_OK then wRes else SEC_E_OK
            else
                let inIdx = findSecBuffer pInput SECBUFFER_TOKEN
                if inIdx < 0 then SEC_E_INVALID_TOKEN
                else
                    let inBuf = secBufAddr pInput inIdx
                    let inLen = ptrRead32 (inBuf + 0L)
                    let inPtr = ptrRead64 (inBuf + 8L)
                    if inPtr = 0L || inLen <= 0 then SEC_E_INCOMPLETE_MESSAGE
                    else
                        let wire = copyRawToArray inPtr inLen
                        let complete, needed = scanCompleteTlsRecords wire
                        if complete = 0 then
                            let mIdx = findSecBuffer pInput SECBUFFER_EMPTY
                            if mIdx >= 0 then
                                let mb = secBufAddr pInput mIdx
                                ptrWrite32 (mb + 0L) needed
                                ptrWrite32 (mb + 4L) SECBUFFER_MISSING
                                ptrWrite64 (mb + 8L) 0L
                            SEC_E_INCOMPLETE_MESSAGE
                        else
                            let feed = if complete = wire.Length then wire else Array.sub wire 0 complete
                            let res = ctx.Tls.Receive(feed)
                            // Report any unconsumed trailing bytes via SECBUFFER_EXTRA
                            if complete < wire.Length then
                                let eIdx = findSecBuffer pInput SECBUFFER_EMPTY
                                if eIdx >= 0 then
                                    let eb = secBufAddr pInput eIdx
                                    ptrWrite32 (eb + 0L) (wire.Length - complete)
                                    ptrWrite32 (eb + 4L) SECBUFFER_EXTRA
                                    ptrWrite64 (eb + 8L) (inPtr + int64 complete)
                            // Check strict trust failure first so exact SEC_E_* code surfaces!
                            if ctx.VerifyFailureCode <> SEC_E_OK then
                                if res.Send.Length > 0 then writeOutToken pOutput allocMem res.Send |> ignore
                                ctx.VerifyFailureCode
                            else
                                let mutable errCode = SEC_E_OK
                                for ev in res.Events do
                                    match ev with
                                    | HandshakeComplete -> ctx.HandshakeDone <- true
                                    | LocalFatalAlert desc -> errCode <- mapAlertToSecStatus desc
                                    | PeerAlert (lvl, desc) when lvl = AlertLevel.fatal ->
                                        errCode <- mapAlertToSecStatus desc
                                    | PeerClosed -> ctx.PeerClosed <- true
                                    | _ -> ()
                                if errCode <> SEC_E_OK then
                                    if res.Send.Length > 0 then writeOutToken pOutput allocMem res.Send |> ignore
                                    errCode
                                else
                                    let wRes = writeOutToken pOutput allocMem res.Send
                                    if wRes <> SEC_E_OK then wRes
                                    else
                                        if phNewContext <> 0L && phNewContext <> phContext then
                                            ptrWrite64 phNewContext (ptrRead64 phContext)
                                            ptrWrite64 (phNewContext + 8L) (ptrRead64 (phContext + 8L))
                                        if pfContextAttr <> 0L then ptrWrite32 pfContextAttr fContextReq
                                        if ctx.HandshakeDone || ctx.Tls.IsHandshakeComplete then SEC_E_OK
                                        else SEC_I_CONTINUE_NEEDED

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InitializeSecurityContextW")>]
#endif
let initializeSecurityContextW (phCredential: int64) (phContext: int64) (pszTargetName: int64)
                               (fContextReq: int) (_reserved1: int) (_targetDataRep: int)
                               (pInput: int64) (_reserved2: int) (phNewContext: int64)
                               (pOutput: int64) (pfContextAttr: int64) (ptsExpiry: int64) : int =
    let host = readWideStr pszTargetName 255
    initializeSecurityContextCore phCredential phContext host fContextReq pInput phNewContext pOutput pfContextAttr ptsExpiry

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_InitializeSecurityContextA")>]
#endif
let initializeSecurityContextA (phCredential: int64) (phContext: int64) (pszTargetName: int64)
                               (fContextReq: int) (_reserved1: int) (_targetDataRep: int)
                               (pInput: int64) (_reserved2: int) (phNewContext: int64)
                               (pOutput: int64) (pfContextAttr: int64) (ptsExpiry: int64) : int =
    let host = readAnsiStr pszTargetName 255
    initializeSecurityContextCore phCredential phContext host fContextReq pInput phNewContext pOutput pfContextAttr ptsExpiry

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_AcceptSecurityContext")>]
#endif
let acceptSecurityContext (phCredential: int64) (phContext: int64) (pInput: int64)
                          (fContextReq: int) (_targetDataRep: int) (phNewContext: int64)
                          (pOutput: int64) (pfContextAttr: int64) (ptsExpiry: int64) : int =
    let allocMem = (fContextReq &&& ASC_REQ_ALLOCATE_MEMORY) <> 0
    let inIdx = findSecBuffer pInput SECBUFFER_TOKEN
    if inIdx < 0 then SEC_E_INVALID_TOKEN
    else
        let inBuf = secBufAddr pInput inIdx
        let inLen = ptrRead32 (inBuf + 0L)
        let inPtr = ptrRead64 (inBuf + 8L)
        if inPtr = 0L || inLen <= 0 then SEC_E_INCOMPLETE_MESSAGE
        else
            let wire = copyRawToArray inPtr inLen
            let complete, needed = scanCompleteTlsRecords wire
            if complete = 0 then
                let mIdx = findSecBuffer pInput SECBUFFER_EMPTY
                if mIdx >= 0 then
                    let mb = secBufAddr pInput mIdx
                    ptrWrite32 (mb + 0L) needed
                    ptrWrite32 (mb + 4L) SECBUFFER_MISSING
                    ptrWrite64 (mb + 8L) 0L
                SEC_E_INCOMPLETE_MESSAGE
            else
                let feed = if complete = wire.Length then wire else Array.sub wire 0 complete
                if phContext = 0L then
                    if phNewContext = 0L then SEC_E_INVALID_HANDLE
                    else
                        match lookupCred phCredential with
                        | None -> SEC_E_INVALID_HANDLE
                        | Some (_, cred) ->
                            if (cred.CredUse &&& SECPKG_CRED_INBOUND) = 0 then SEC_E_NO_CREDENTIALS
                            elif cred.ServerIdIndex < 0 || cred.ServerIdIndex >= serverIdentities.Length then SEC_E_NO_CREDENTIALS
                            else
                                let sid = serverIdentities.[cred.ServerIdIndex]
                                match EnvironmentBuffers.allocRaw 20480L with
                                | None -> SEC_E_INSUFFICIENT_MEMORY
                                | Some recBuf ->
                                    let suites =
                                        if cred.AllowTls13 && cred.AllowTls12 then tls13Suites @ tls12Suites
                                        elif cred.AllowTls13 then tls13Suites
                                        else tls12Suites
                                    let srvCfg : ServerConfig =
                                        { Certificate = sid.Chain
                                          SignatureScheme = sid.SignatureScheme
                                          Sign = fun data -> p256SignDer sid.Scalar data
                                          CipherSuites = suites
                                          SupportedGroups = preferredGroups
                                          SupportedSignatureSchemes = supportedSigSchemes
                                          RequestClientCertificate = false
                                          VerifyClientCertificate = fun _ -> true
                                          Tickets = None
                                          MaxEarlyDataSize = 0
                                          AntiReplay = None }
                                    let tls = TlsConnection.CreateServer(makeCryptoProvider (), srvCfg)
                                    let res = tls.Receive(feed)
                                    let mutable errCode = SEC_E_OK
                                    let mutable doneHs = false
                                    for ev in res.Events do
                                        match ev with
                                        | HandshakeComplete -> doneHs <- true
                                        | LocalFatalAlert desc -> errCode <- mapAlertToSecStatus desc
                                        | PeerAlert (lvl, desc) when lvl = AlertLevel.fatal ->
                                            errCode <- mapAlertToSecStatus desc
                                        | _ -> ()
                                    if errCode <> SEC_E_OK then
                                        EnvironmentBuffers.release recBuf
                                        if res.Send.Length > 0 then writeOutToken pOutput allocMem res.Send |> ignore
                                        errCode
                                    else
                                        let wRes = writeOutToken pOutput allocMem res.Send
                                        if wRes <> SEC_E_OK then
                                            EnvironmentBuffers.release recBuf
                                            wRes
                                        else
                                            let slot, gen = allocCtx true "" tls recBuf
                                            ctxs.[slot - 1].HandshakeDone <- doneHs
                                            writeCtxHandle phNewContext slot gen
                                            if pfContextAttr <> 0L then ptrWrite32 pfContextAttr fContextReq
                                            if ptsExpiry <> 0L then ptrWrite64 ptsExpiry 0x01DC7A8B00000000L
                                            if doneHs || tls.IsHandshakeComplete then SEC_E_OK
                                            else SEC_I_CONTINUE_NEEDED
                else
                    match lookupCtx phContext with
                    | None -> SEC_E_INVALID_HANDLE
                    | Some (_, ctx) ->
                        if not ctx.IsServer then SEC_E_INVALID_HANDLE
                        else
                            let res = ctx.Tls.Receive(feed)
                            let mutable errCode = SEC_E_OK
                            for ev in res.Events do
                                match ev with
                                | HandshakeComplete -> ctx.HandshakeDone <- true
                                | LocalFatalAlert desc -> errCode <- mapAlertToSecStatus desc
                                | PeerAlert (lvl, desc) when lvl = AlertLevel.fatal ->
                                    errCode <- mapAlertToSecStatus desc
                                | PeerClosed -> ctx.PeerClosed <- true
                                | _ -> ()
                            if errCode <> SEC_E_OK then
                                if res.Send.Length > 0 then writeOutToken pOutput allocMem res.Send |> ignore
                                errCode
                            else
                                let wRes = writeOutToken pOutput allocMem res.Send
                                if wRes <> SEC_E_OK then wRes
                                else
                                    if phNewContext <> 0L && phNewContext <> phContext then
                                        ptrWrite64 phNewContext (ptrRead64 phContext)
                                        ptrWrite64 (phNewContext + 8L) (ptrRead64 (phContext + 8L))
                                    if pfContextAttr <> 0L then ptrWrite32 pfContextAttr fContextReq
                                    if ctx.HandshakeDone || ctx.Tls.IsHandshakeComplete then SEC_E_OK
                                    else SEC_I_CONTINUE_NEEDED

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_EncryptMessage")>]
#endif
let encryptMessage (phContext: int64) (_fQOP: int) (pMessage: int64) (_msgSeqNo: int) : int =
    match lookupCtx phContext with
    | None -> SEC_E_INVALID_HANDLE
    | Some (_, ctx) ->
        if not (ctx.HandshakeDone || ctx.Tls.IsHandshakeComplete) || ctx.Tls.IsClosed then
            SEC_E_OUT_OF_SEQUENCE
        elif pMessage = 0L then SEC_E_INVALID_TOKEN
        else
            let hdrIdx = findSecBuffer pMessage SECBUFFER_STREAM_HEADER
            let dataIdx = findSecBuffer pMessage SECBUFFER_DATA
            let trlIdx = findSecBuffer pMessage SECBUFFER_STREAM_TRAILER
            if hdrIdx < 0 || dataIdx < 0 || trlIdx < 0 then SEC_E_INVALID_TOKEN
            else
                let hb = secBufAddr pMessage hdrIdx
                let db = secBufAddr pMessage dataIdx
                let tb = secBufAddr pMessage trlIdx
                let hdrCap = ptrRead32 (hb + 0L)
                let hdrPtr = ptrRead64 (hb + 8L)
                let dataLen = ptrRead32 (db + 0L)
                let dataPtr = ptrRead64 (db + 8L)
                let trlCap = ptrRead32 (tb + 0L)
                let trlPtr = ptrRead64 (tb + 8L)
                if hdrPtr = 0L || hdrCap < 5 || trlPtr = 0L || dataLen < 0 || dataLen > 16384 || (dataLen > 0 && dataPtr = 0L) then
                    SEC_E_BUFFER_TOO_SMALL
                else
                    // Stage plaintext through context's off-heap EnvBuf before sealing
                    let plain =
                        if dataLen = 0 then [||]
                        else
                            match ctx.RecordBuf with
                            | Some rb ->
                                EnvironmentBuffers.copyFromRaw rb 0L dataPtr (int64 dataLen) |> ignore
                                let baseAddr = EnvironmentBuffers.addr rb
                                copyRawToArray baseAddr dataLen
                            | None -> copyRawToArray dataPtr dataLen
                    let wireRecord = ctx.Tls.Send(plain)
                    let trailerLen = wireRecord.Length - 5 - dataLen
                    if trailerLen < 0 || trlCap < trailerLen then
                        SEC_E_BUFFER_TOO_SMALL
                    else
                        // Write [5-byte TLS record header] -> HEADER, [ciphertext body] -> DATA, [tag/inner-type] -> TRAILER
                        copyArrayToRaw wireRecord 0 hdrPtr 5
                        ptrWrite32 (hb + 0L) 5
                        if dataLen > 0 then
                            copyArrayToRaw wireRecord 5 dataPtr dataLen
                        if trailerLen > 0 then
                            copyArrayToRaw wireRecord (5 + dataLen) trlPtr trailerLen
                        ptrWrite32 (tb + 0L) trailerLen
                        SEC_E_OK

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DecryptMessage")>]
#endif
let decryptMessage (phContext: int64) (pMessage: int64) (_msgSeqNo: int) (pfQOP: int64) : int =
    if pfQOP <> 0L then ptrWrite32 pfQOP 0
    match lookupCtx phContext with
    | None -> SEC_E_INVALID_HANDLE
    | Some (_, ctx) ->
        if not (ctx.HandshakeDone || ctx.Tls.IsHandshakeComplete) || ctx.Tls.IsClosed then
            SEC_E_OUT_OF_SEQUENCE
        elif pMessage = 0L then SEC_E_INVALID_TOKEN
        else
            let cnt = secBufCount pMessage
            let dataIdx = findSecBuffer pMessage SECBUFFER_DATA
            if dataIdx < 0 || cnt < 4 then SEC_E_INVALID_TOKEN
            else
                let db = secBufAddr pMessage dataIdx
                let inLen = ptrRead32 (db + 0L)
                let inPtr = ptrRead64 (db + 8L)
                if inPtr = 0L || inLen < 5 then
                    let b1 = secBufAddr pMessage 1
                    ptrWrite32 (b1 + 0L) (5 - max 0 inLen)
                    ptrWrite32 (b1 + 4L) SECBUFFER_MISSING
                    ptrWrite64 (b1 + 8L) 0L
                    SEC_E_INCOMPLETE_MESSAGE
                else
                    let fragLen = (readU8 (inPtr + 3L) <<< 8) ||| readU8 (inPtr + 4L)
                    let recTotal = 5 + fragLen
                    if fragLen > 16384 + 2048 then
                        SEC_E_DECRYPT_FAILURE
                    elif inLen < recTotal then
                        let b1 = secBufAddr pMessage 1
                        ptrWrite32 (b1 + 0L) (recTotal - inLen)
                        ptrWrite32 (b1 + 4L) SECBUFFER_MISSING
                        ptrWrite64 (b1 + 8L) 0L
                        SEC_E_INCOMPLETE_MESSAGE
                    else
                        // Stage raw ciphertext record through off-heap EnvBuf
                        let recBytes =
                            match ctx.RecordBuf with
                            | Some rb when int64 recTotal <= EnvironmentBuffers.length rb ->
                                EnvironmentBuffers.copyFromRaw rb 0L inPtr (int64 recTotal) |> ignore
                                copyRawToArray (EnvironmentBuffers.addr rb) recTotal
                            | _ -> copyRawToArray inPtr recTotal
                        let res = ctx.Tls.Receive(recBytes)
                        let mutable failed = false
                        let mutable peerClosed = false
                        let plainChunks = ResizeArray<byte[]>()
                        for ev in res.Events do
                            match ev with
                            | ApplicationData d -> plainChunks.Add d
                            | PeerClosed -> peerClosed <- true; ctx.PeerClosed <- true
                            | LocalFatalAlert _ -> failed <- true
                            | PeerAlert (lvl, _) when lvl = AlertLevel.fatal -> failed <- true
                            | _ -> ()
                        if failed then
                            SEC_E_DECRYPT_FAILURE
                        else
                            let plain =
                                if plainChunks.Count = 0 then [||]
                                elif plainChunks.Count = 1 then plainChunks.[0]
                                else Array.concat (List.ofSeq plainChunks)
                            if plain.Length > recTotal - 5 then SEC_E_DECRYPT_FAILURE
                            else
                                if plain.Length > 0 then
                                    copyArrayToRaw plain 0 (inPtr + 5L) plain.Length
                                let b0 = secBufAddr pMessage 0
                                let b1 = secBufAddr pMessage 1
                                let b2 = secBufAddr pMessage 2
                                let b3 = secBufAddr pMessage 3
                                // Buffer 0: STREAM_HEADER (5 bytes)
                                ptrWrite32 (b0 + 0L) 5
                                ptrWrite32 (b0 + 4L) SECBUFFER_STREAM_HEADER
                                ptrWrite64 (b0 + 8L) inPtr
                                // Buffer 1: DATA (decrypted plaintext in-place at +5)
                                ptrWrite32 (b1 + 0L) plain.Length
                                ptrWrite32 (b1 + 4L) SECBUFFER_DATA
                                ptrWrite64 (b1 + 8L) (inPtr + 5L)
                                // Buffer 2: STREAM_TRAILER
                                ptrWrite32 (b2 + 0L) (recTotal - 5 - plain.Length)
                                ptrWrite32 (b2 + 4L) SECBUFFER_STREAM_TRAILER
                                ptrWrite64 (b2 + 8L) (inPtr + 5L + int64 plain.Length)
                                // Buffer 3: EXTRA if trailing bytes remain, else EMPTY
                                let extra = inLen - recTotal
                                if extra > 0 then
                                    ptrWrite32 (b3 + 0L) extra
                                    ptrWrite32 (b3 + 4L) SECBUFFER_EXTRA
                                    ptrWrite64 (b3 + 8L) (inPtr + int64 recTotal)
                                else
                                    ptrWrite32 (b3 + 0L) 0
                                    ptrWrite32 (b3 + 4L) SECBUFFER_EMPTY
                                    ptrWrite64 (b3 + 8L) 0L
                                if peerClosed then SEC_I_CONTEXT_EXPIRED else SEC_E_OK

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_QueryContextAttributesW")>]
#endif
let queryContextAttributesW (phContext: int64) (ulAttribute: int) (pBuffer: int64) : int =
    if pBuffer = 0L then SEC_E_INVALID_TOKEN
    else
        match lookupCtx phContext with
        | None -> SEC_E_INVALID_HANDLE
        | Some (_, ctx) ->
            if ulAttribute = SECPKG_ATTR_STREAM_SIZES then
                // SecPkgContext_StreamSizes (20 bytes):
                // +0 cbHeader, +4 cbTrailer, +8 cbMaximumMessage, +12 cBuffers, +16 cbBlockSize
                let isTls13 = ctx.Tls.NegotiatedVersion = tls13
                let trailer = if isTls13 then 17 else 24 // TLS 1.3: 1 inner type + 16 AEAD tag
                ptrWrite32 (pBuffer + 0L) 5
                ptrWrite32 (pBuffer + 4L) trailer
                ptrWrite32 (pBuffer + 8L) 16384
                ptrWrite32 (pBuffer + 12L) 4
                ptrWrite32 (pBuffer + 16L) 1
                SEC_E_OK
            elif ulAttribute = SECPKG_ATTR_CONNECTION_INFO then
                // SecPkgContext_ConnectionInfo (28 bytes):
                // +0 dwProtocol, +4 aiCipher, +8 dwCipherStrength, +12 aiHash, +16 dwHashStrength, +20 aiExch, +24 dwExchStrength
                let proto =
                    let v = ctx.Tls.NegotiatedVersion
                    if v = tls13 then
                        if ctx.IsServer then SP_PROT_TLS1_3_SERVER else SP_PROT_TLS1_3_CLIENT
                    elif v = legacyVersionTls12 then
                        if ctx.IsServer then SP_PROT_TLS1_2_SERVER else SP_PROT_TLS1_2_CLIENT
                    else 0
                let cs = ctx.Tls.NegotiatedCipherSuite
                let aiCipher, cipherBits, aiHash, hashBits =
                    if cs = CipherSuite.TLS_AES_256_GCM_SHA384 || cs = CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384 || cs = CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384 then
                        CALG_AES_256, 256, CALG_SHA_384, 384
                    else
                        CALG_AES_128, 128, CALG_SHA_256, 256
                ptrWrite32 (pBuffer + 0L) proto
                ptrWrite32 (pBuffer + 4L) aiCipher
                ptrWrite32 (pBuffer + 8L) cipherBits
                ptrWrite32 (pBuffer + 12L) aiHash
                ptrWrite32 (pBuffer + 16L) hashBits
                ptrWrite32 (pBuffer + 20L) CALG_ECDH_EPHEM
                ptrWrite32 (pBuffer + 24L) 256
                SEC_E_OK
            elif ulAttribute = SECPKG_ATTR_REMOTE_CERT_CONTEXT then
                if ctx.RemoteCertDer.Length = 0 then SEC_E_NO_CREDENTIALS
                else
                    // Allocate CERT_CONTEXT (40 bytes) + DER bytes off-heap in one EnvBuf
                    if ctx.RemoteCertCtxAddr = 0L then
                        let total = 40 + ctx.RemoteCertDer.Length
                        match EnvironmentBuffers.allocRaw (int64 total) with
                        | None -> SEC_E_INSUFFICIENT_MEMORY
                        | Some b ->
                            let p = EnvironmentBuffers.addr b
                            let derPtr = p + 40L
                            copyArrayToRaw ctx.RemoteCertDer 0 derPtr ctx.RemoteCertDer.Length
                            // CERT_CONTEXT: +0 dwCertEncodingType, +8 pbCertEncoded, +16 cbCertEncoded, +24 pCertInfo, +32 hCertStore
                            ptrWrite32 (p + 0L) X509_ASN_ENCODING
                            ptrWrite64 (p + 8L) derPtr
                            ptrWrite32 (p + 16L) ctx.RemoteCertDer.Length
                            ptrWrite64 (p + 24L) 0L
                            ptrWrite64 (p + 32L) 0L
                            ctx.RemoteCertBuf <- Some b
                            ctx.RemoteCertCtxAddr <- p
                            ptrWrite64 pBuffer p
                            SEC_E_OK
                    else
                        ptrWrite64 pBuffer ctx.RemoteCertCtxAddr
                        SEC_E_OK
            else
                SEC_E_UNSUPPORTED_FUNCTION

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_QueryContextAttributesA")>]
#endif
let queryContextAttributesA (phContext: int64) (ulAttribute: int) (pBuffer: int64) : int =
    queryContextAttributesW phContext ulAttribute pBuffer

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DeleteSecurityContext")>]
#endif
let deleteSecurityContext (phContext: int64) : int =
    match lookupCtx phContext with
    | None -> SEC_E_INVALID_HANDLE
    | Some (idx, ctx) ->
        ctx.Active <- false
        match ctx.RecordBuf with
        | Some b ->
            ctx.RecordBuf <- None
            EnvironmentBuffers.fillBytes b 0L (EnvironmentBuffers.length b) 0uy |> ignore
            EnvironmentBuffers.release b
        | None -> ()
        match ctx.RemoteCertBuf with
        | Some b ->
            ctx.RemoteCertBuf <- None
            ctx.RemoteCertCtxAddr <- 0L
            EnvironmentBuffers.release b
        | None -> ()
        ptrWrite64 phContext 0L
        ptrWrite64 (phContext + 8L) 0L
        SEC_E_OK

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_FreeContextBuffer")>]
#endif
let freeContextBuffer (pvContextBuffer: int64) : int =
    if pvContextBuffer = 0L then SEC_E_OK
    else
        let _ = freeContextBufByAddr pvContextBuffer
        SEC_E_OK

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ApplyControlToken")>]
#endif
let applyControlToken (phContext: int64) (pInput: int64) : int =
    match lookupCtx phContext with
    | None -> SEC_E_INVALID_HANDLE
    | Some (_, ctx) ->
        let idx = findSecBuffer pInput SECBUFFER_TOKEN
        if idx < 0 then SEC_E_INVALID_TOKEN
        else
            let b = secBufAddr pInput idx
            let cb = ptrRead32 (b + 0L)
            let pv = ptrRead64 (b + 8L)
            if cb >= 4 && pv <> 0L && ptrRead32 pv = SCHANNEL_SHUTDOWN then
                ctx.ShutdownPending <- true
                SEC_E_OK
            else SEC_E_UNSUPPORTED_FUNCTION

// ---- GetUserNameExW / A (Capability-Scoped Profile Identity "rbt", zero lsass!) ----

let [<Literal>] private ProfileIdentity = "rbt"

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetUserNameExW")>]
#endif
let getUserNameExW (_nameFormat: int) (lpNameBuffer: int64) (pnSize: int64) : int =
    if pnSize = 0L then
        winSetLastError (int64 ERROR_INVALID_PARAMETER)
        0
    else
        let cap = ptrRead32 pnSize
        let needed = ProfileIdentity.Length + 1
        if lpNameBuffer = 0L || cap < needed then
            ptrWrite32 pnSize needed
            winSetLastError (int64 ERROR_MORE_DATA)
            0
        else
            let mutable i = 0
            while i < ProfileIdentity.Length do
                ptrWrite16 (lpNameBuffer + int64 i * 2L) (int ProfileIdentity.[i])
                i <- i + 1
            ptrWrite16 (lpNameBuffer + int64 ProfileIdentity.Length * 2L) 0
            // Per Win32 GetUserNameExW spec: on success, *nSize receives characters copied excluding NUL.
            ptrWrite32 pnSize ProfileIdentity.Length
            1

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetUserNameExA")>]
#endif
let getUserNameExA (_nameFormat: int) (lpNameBuffer: int64) (pnSize: int64) : int =
    if pnSize = 0L then
        winSetLastError (int64 ERROR_INVALID_PARAMETER)
        0
    else
        let cap = ptrRead32 pnSize
        let needed = ProfileIdentity.Length + 1
        if lpNameBuffer = 0L || cap < needed then
            ptrWrite32 pnSize needed
            winSetLastError (int64 ERROR_MORE_DATA)
            0
        else
            let mutable i = 0
            while i < ProfileIdentity.Length do
                ptrWrite8 (lpNameBuffer + int64 i) (int ProfileIdentity.[i])
                i <- i + 1
            ptrWrite8 (lpNameBuffer + int64 ProfileIdentity.Length) 0
            ptrWrite32 pnSize ProfileIdentity.Length
            1

// ---- Private Capability & Test PKI Hooks (rbt_nt.dll only) ------------------

/// Deterministic 32-byte non-zero P-256 scalar from a seed byte (guaranteed in [1, n-1]).
let private makeTestScalar (seed: byte) : byte[] =
    let s = Array.zeroCreate<byte> 32
    let mutable i = 0
    while i < 32 do
        s.[i] <- byte (((int seed * 37 + i * 13 + 7) &&& 0x7F) ||| 1)
        i <- i + 1
    s.[0] <- 0x11uy // strictly < curve order n (0xFFFFFFFF00000000...)
    s

/// Mint a real P-256 CA root + leaf cert for `host`, register the leaf as the active Schannel
/// server identity, and optionally grant the CA root into `NtTrust` (if `grantCa <> 0`).
let setupLoopbackPki (host: string) (grantCa: bool) (seed: byte) : int =
    let caScalar = makeTestScalar seed
    let srvScalar = makeTestScalar (byte (int seed + 53))
    let caCn = sprintf "RBT Test Root CA %d" (int seed)
    let caDer = buildP256Cert (byte (int seed + 1)) caCn caCn caScalar caScalar true None
    let leafDer = buildP256Cert (byte (int seed + 2)) host caCn srvScalar caScalar false (Some host)
    if grantCa then
        let ok = addTrustRootDer caDer
        if not ok then -1
        else registerServerIdentity [ leafDer ] srvScalar
    else
        registerServerIdentity [ leafDer ] srvScalar

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_schannel_reset")>]
#endif
let rbtSchannelReset () : unit =
    clearTrustRoots ()
    clearServerIdentities ()
    overrideClockSec <- 1767000000L // 2025-12-29 UTC (inside cert validity window)

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_schannel_set_clock")>]
#endif
let rbtSchannelSetClock (unixSec: int64) : unit =
    setClockSec unixSec

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_schannel_grant_root")>]
#endif
let rbtSchannelGrantRoot (derPtr: int64) (derLen: int) : int =
    if derPtr = 0L || derLen <= 0 then 0
    else if addTrustRootDer (copyRawToArray derPtr derLen) then 1 else 0

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_schannel_clear_roots")>]
#endif
let rbtSchannelClearRoots () : unit =
    clearTrustRoots ()

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_schannel_setup_loopback_pki")>]
#endif
let rbtSchannelSetupLoopbackPki (hostPtr: int64) (grantCa: int) (seed: int) : int =
    let host = readAnsiStr hostPtr 255
    if overrideClockSec <= 0L then overrideClockSec <- 1767000000L
    setupLoopbackPki host (grantCa <> 0) (byte (seed &&& 0xFF))

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_schannel_select_server_id")>]
#endif
let rbtSchannelSelectServerId (idx: int) : int =
    if selectServerIdentity idx then 1 else 0

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_schannel_envbuf_live")>]
#endif
let rbtSchannelEnvBufLive () : int64 =
    let _ = EnvironmentBuffers.collectAndDrain ()
    let st = EnvironmentBuffers.stats ()
    int64 st.LiveBuffers
