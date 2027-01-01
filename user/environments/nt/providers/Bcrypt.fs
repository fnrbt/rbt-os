/// Pure-F# Windows CNG (bcrypt.dll) provider inside rbt_nt.dll.
///
/// Architecture:
/// - Zero C production code: every BCrypt* entry is an UnmanagedCallersOnly F# function
///   in rbt_nt.dll, published behind a code-free bcrypt.dll PE forwarder facade.
/// - Typed F# objects (AlgObj, HashObj, KeyObj) live in rbt_nt.dll's unified managed heap
///   behind a generational handle table that never collides with Win10+ CNG pseudo-handles.
/// - Bulk caller payloads (plaintext, ciphertext, hash input, AAD, salt, password, RNG output)
///   NEVER enter the managed F# GC heap: raw native pointers flow directly to rbt-crypto
///   machine-code routines.
/// - Cryptographic state contexts (HASH_CTX 224 B, HMAC_CTX 448 B, AES_CTX 1472 B) live in
///   non-moving process-heap memory (HeapAlloc/HeapFree) and are zeroed on destroy so the
///   moving semispace GC never retains stale copies of key schedules or HMAC keys.
module NtBcrypt

open System.Runtime.InteropServices

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

// ---- raw memory & CPU intrinsics --------------------------------------------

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

[<CompilerIntrinsic("call_raw2")>]
let private callRaw2 (fn: int64) (a: int64) (b: int64) : int64 = failwith "intrinsic"

let mutable private entropyHookFn : int64 = 0L

// ---- kernel32 non-moving heap for fixed-size crypto contexts ----------------

[<CompilerIntrinsic("win64:GetProcessHeap")>]
let private winGetProcessHeap () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:HeapAlloc")>]
let private winHeapAlloc (heap: int64) (flags: int64) (bytes: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("win64:HeapFree")>]
let private winHeapFree (heap: int64) (flags: int64) (ptr: int64) : int64 = failwith "intrinsic"

// ---- rbt-crypto machine-code intrinsics (SysV x86-64, non-allocating) -------

[<CompilerIntrinsic("crypto_cpu_features")>]
let private cryptoCpuFeatures () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("crypto_rand_fill")>]
let private cryptoRandFill (out: int64) (len: int64) (useSeed: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("crypto_hash")>]
let private cryptoHash (alg: int64) (out: int64) (data: int64) (len: int64) (feat: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("crypto_hash_init")>]
let private cryptoHashInit (ctx: int64) (alg: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("crypto_hash_update")>]
let private cryptoHashUpdate (ctx: int64) (data: int64) (len: int64) (feat: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("crypto_hash_final")>]
let private cryptoHashFinal (ctx: int64) (out: int64) (feat: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("crypto_hmac")>]
let private cryptoHmac (alg: int64) (out: int64) (key: int64) (keyLen: int64) (msg: int64) (msgLen: int64) (feat: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("crypto_hmac_init")>]
let private cryptoHmacInit (ctx: int64) (alg: int64) (key: int64) (keyLen: int64) (feat: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("crypto_hmac_update")>]
let private cryptoHmacUpdate (ctx: int64) (data: int64) (len: int64) (feat: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("crypto_hmac_final")>]
let private cryptoHmacFinal (ctx: int64) (out: int64) (feat: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("crypto_pbkdf2")>]
let private cryptoPbkdf2 (alg: int64) (out: int64) (outLen: int64) (pass: int64) (passLen: int64) (salt: int64) (saltLen: int64) (iters: int64) (feat: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("crypto_aes_init")>]
let private cryptoAesInit (ctx: int64) (key: int64) (keyLen: int64) (feat: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("crypto_aes_ecb_encrypt")>]
let private cryptoAesEcbEncrypt (ctx: int64) (inp: int64) (out: int64) (nblocks: int64) (feat: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("crypto_aes_ecb_decrypt")>]
let private cryptoAesEcbDecrypt (ctx: int64) (inp: int64) (out: int64) (nblocks: int64) (feat: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("crypto_aes_cbc_encrypt")>]
let private cryptoAesCbcEncrypt (ctx: int64) (iv: int64) (inp: int64) (out: int64) (nblocks: int64) (feat: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("crypto_aes_cbc_decrypt")>]
let private cryptoAesCbcDecrypt (ctx: int64) (iv: int64) (inp: int64) (out: int64) (nblocks: int64) (feat: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("crypto_aes_gcm_encrypt")>]
let private cryptoAesGcmEncrypt (ctx: int64) (iv: int64) (ivLen: int64) (aad: int64) (aadLen: int64) (inp: int64) (out: int64) (len: int64) (tag: int64) (tagLen: int64) (feat: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("crypto_aes_gcm_decrypt")>]
let private cryptoAesGcmDecrypt (ctx: int64) (iv: int64) (ivLen: int64) (aad: int64) (aadLen: int64) (inp: int64) (out: int64) (len: int64) (tag: int64) (tagLen: int64) (feat: int64) : int64 = failwith "intrinsic"

// ---- constants --------------------------------------------------------------

[<Literal>]
let private Low32 = 0xFFFFFFFFL

[<Literal>]
let private HeapZeroMemory = 0x00000008L

// NTSTATUS (sign-extended 32-bit)
[<Literal>]
let private StatusSuccess = 0L
[<Literal>]
let private StatusInvalidHandle = -1073741816L       // 0xC0000008
[<Literal>]
let private StatusInvalidParameter = -1073741811L    // 0xC000000D
[<Literal>]
let private StatusNoMemory = -1073741801L            // 0xC0000017
[<Literal>]
let private StatusBufferTooSmall = -1073741789L      // 0xC0000023
[<Literal>]
let private StatusDataError = -1073741762L           // 0xC000003E
[<Literal>]
let private StatusNotSupported = -1073741637L        // 0xC00000BB
[<Literal>]
let private StatusInvalidBufferSize = -1073741306L   // 0xC0000206
[<Literal>]
let private StatusNotFound = -1073741275L            // 0xC0000225
[<Literal>]
let private StatusAuthTagMismatch = -1073700862L     // 0xC000A002

// rbt-crypto constants
[<Literal>]
let private FeatRdrand = 8L
[<Literal>]
let private FeatRdseed = 16L

[<Literal>]
let private HashCtxSize = 224L
[<Literal>]
let private HmacCtxSize = 448L
[<Literal>]
let private AesCtxSize = 1472L

// Scratch layout (256 bytes in non-moving heap, used only inside serialized managed calls):
//   +0..15   : CBC IV working buffer (16 B)
//   +16..31  : CBC block / PKCS#7 padding buffer (16 B)
//   +32..47  : CBC saved ciphertext block for in-place decrypt (16 B)
//   +48..63  : dummy non-null empty buffer for 0-length slices (16 B)
//   +64..127 : DRBG state (32 B key || 8 B counter || 24 B entropy input)
//   +128..191: DRBG output / rekey temp (64 B)
[<Literal>]
let private ScratchBytes = 256L
[<Literal>]
let private ScratchIv = 0L
[<Literal>]
let private ScratchBlk = 16L
[<Literal>]
let private ScratchSaved = 32L
[<Literal>]
let private ScratchEmpty = 48L
[<Literal>]
let private ScratchDrbg = 64L
[<Literal>]
let private ScratchDrbgOut = 128L

// CNG flags
[<Literal>]
let private FlagHmac = 0x00000008L
[<Literal>]
let private FlagHashReusable = 0x00000020L
[<Literal>]
let private FlagBlockPadding = 0x00000001L
[<Literal>]
let private FlagRngUseEntropyInBuffer = 0x00000001L
[<Literal>]
let private FlagRngSystemPreferred = 0x00000002L

// BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO offsets (Win64)
[<Literal>]
let private AuthInfoMinSize = 88L
[<Literal>]
let private AuthInfoVersion = 1L
[<Literal>]
let private AuthInfoCbSize = 0L
[<Literal>]
let private AuthInfoDwVersion = 4L
[<Literal>]
let private AuthInfoPbNonce = 8L
[<Literal>]
let private AuthInfoCbNonce = 16L
[<Literal>]
let private AuthInfoPbAuthData = 24L
[<Literal>]
let private AuthInfoCbAuthData = 32L
[<Literal>]
let private AuthInfoPbTag = 40L
[<Literal>]
let private AuthInfoCbTag = 48L
[<Literal>]
let private AuthInfoDwFlags = 80L

// ---- runtime state & non-moving memory helpers ------------------------------

let mutable private cachedFeat = -1L
let mutable private scratchPtr = 0L
let mutable private drbgSeeded = false

let private getFeat () : int64 =
    if cachedFeat < 0L then
        cachedFeat <- cryptoCpuFeatures ()
    cachedFeat

let private u32 (v: int64) : int64 = v &&& Low32

let private readU32 (addr: int64) : int64 = int64 (ptrRead32 addr) &&& Low32

let private readU16 (addr: int64) : int = ptrRead16 addr &&& 0xFFFF

let private readU8 (addr: int64) : int = ptrRead8 addr &&& 0xFF

let private zeroMem (addr: int64) (len: int64) : unit =
    if addr <> 0L && len > 0L then
        let mutable i = 0L
        while i + 8L <= len do
            ptrWrite64 (addr + i) 0L
            i <- i + 8L
        while i < len do
            ptrWrite8 (addr + i) 0
            i <- i + 1L

let private copyMem (dst: int64) (src: int64) (len: int64) : unit =
    if dst <> src && len > 0L then
        let mutable i = 0L
        while i + 8L <= len do
            ptrWrite64 (dst + i) (ptrRead64 (src + i))
            i <- i + 8L
        while i < len do
            ptrWrite8 (dst + i) (readU8 (src + i))
            i <- i + 1L

let private allocNative (bytes: int64) : int64 =
    let heap = winGetProcessHeap ()
    if heap = 0L then 0L
    else winHeapAlloc heap HeapZeroMemory bytes

let private freeNative (ptr: int64) (bytes: int64) : unit =
    if ptr <> 0L then
        zeroMem ptr bytes
        let heap = winGetProcessHeap ()
        if heap <> 0L then
            let _ = winHeapFree heap 0L ptr
            ()

let private getScratch () : int64 =
    if scratchPtr <> 0L then scratchPtr
    else
        let p = allocNative ScratchBytes
        if p = 0L then 0L
        elif scratchPtr <> 0L then
            // Another thread initialized scratch while winHeapAlloc released the lock.
            freeNative p ScratchBytes
            scratchPtr
        else
            scratchPtr <- p
            p

// ---- UTF-16LE string helpers (direct raw pointer reading, zero allocation) --

let private asciiUpper (c: int) : int =
    if c >= 97 && c <= 122 then c - 32 else c

/// Case-insensitive comparison of a NUL-terminated UTF-16LE string at `wptr` with ASCII `target`.
let private wcsEqualsIgnoreCase (wptr: int64) (target: string) : bool =
    if wptr = 0L then false
    else
        let len = target.Length
        let mutable i = 0
        let mutable ok = true
        while ok && i < len do
            let wc = readU16 (wptr + int64 (i * 2))
            if asciiUpper wc <> asciiUpper (int target.[i]) then ok <- false
            i <- i + 1
        ok && readU16 (wptr + int64 (len * 2)) = 0

/// Exact comparison of a UTF-16LE buffer `(wptr, cbBytes)` (with or without trailing NUL) with ASCII `target`.
let private wcsBufEquals (wptr: int64) (cbBytes: int64) (target: string) : bool =
    if wptr = 0L || cbBytes < 0L || (cbBytes &&& 1L) <> 0L then false
    else
        let chars = int (cbBytes >>> 1)
        let n = target.Length
        let hasValidLen =
            if chars = n then true
            elif chars = n + 1 && readU16 (wptr + int64 (n * 2)) = 0 then true
            else false
        if not hasValidLen then false
        else
            let mutable i = 0
            let mutable ok = true
            while ok && i < n do
                let wc = readU16 (wptr + int64 (i * 2))
                if asciiUpper wc <> asciiUpper (int target.[i]) then ok <- false
                i <- i + 1
            ok

let private writeUtf16Z (dst: int64) (s: string) : unit =
    let n = s.Length
    let mutable i = 0
    while i < n do
        ptrWrite16 (dst + int64 (i * 2)) (int s.[i])
        i <- i + 1
    ptrWrite16 (dst + int64 (n * 2)) 0

let private utf16ZBytes (s: string) : int64 = int64 ((s.Length + 1) * 2)

// ---- typed F# CNG objects in rbt_nt.dll's unified managed heap --------------

type private AlgKind =
    | AlgSha1
    | AlgSha256
    | AlgSha384
    | AlgSha512
    | AlgAes
    | AlgRng
    | AlgPbkdf2

type private ChainMode =
    | ModeCbc
    | ModeGcm
    | ModeEcb

type private AlgObj =
    { Kind: AlgKind
      IsHmac: bool
      Reusable: bool
      mutable ChainMode: ChainMode
      IsPseudo: bool }

type private HashObj =
    { AlgId: int64
      IsHmac: bool
      Reusable: bool
      DigestLen: int64
      StateBytes: int64
      StatePtr: int64
      InitPtr: int64
      mutable Finalized: bool }

type private KeyObj =
    { KeyBytes: int64
      mutable ChainMode: ChainMode
      CtxPtr: int64 }

type private HandleEntry =
    | SlotEmpty
    | SlotAlg of AlgObj
    | SlotHash of HashObj
    | SlotKey of KeyObj

let private algNameOf (k: AlgKind) : string =
    match k with
    | AlgSha1 -> "SHA1"
    | AlgSha256 -> "SHA256"
    | AlgSha384 -> "SHA384"
    | AlgSha512 -> "SHA512"
    | AlgAes -> "AES"
    | AlgRng -> "RNG"
    | AlgPbkdf2 -> "PBKDF2"

let private hashAlgIdOf (k: AlgKind) : int64 =
    match k with
    | AlgSha1 -> 1L
    | AlgSha256 -> 3L
    | AlgSha384 -> 4L
    | AlgSha512 -> 5L
    | _ -> 0L

let private hashDigestLenOf (k: AlgKind) : int64 =
    match k with
    | AlgSha1 -> 20L
    | AlgSha256 -> 32L
    | AlgSha384 -> 48L
    | AlgSha512 -> 64L
    | _ -> 0L

let private hashBlockLenOf (k: AlgKind) : int64 =
    match k with
    | AlgSha1 | AlgSha256 -> 64L
    | AlgSha384 | AlgSha512 -> 128L
    | _ -> 0L

let private isHashKind (k: AlgKind) : bool =
    match k with
    | AlgSha1 | AlgSha256 | AlgSha384 | AlgSha512 -> true
    | _ -> false

let private chainModeNameOf (m: ChainMode) : string =
    match m with
    | ModeCbc -> "ChainingModeCBC"
    | ModeGcm -> "ChainingModeGCM"
    | ModeEcb -> "ChainingModeECB"

// ---- Win10+ CNG pseudo-handles ----------------------------------------------

let private pseudoSha1 = { Kind = AlgSha1; IsHmac = false; Reusable = false; ChainMode = ModeCbc; IsPseudo = true }
let private pseudoSha256 = { Kind = AlgSha256; IsHmac = false; Reusable = false; ChainMode = ModeCbc; IsPseudo = true }
let private pseudoSha384 = { Kind = AlgSha384; IsHmac = false; Reusable = false; ChainMode = ModeCbc; IsPseudo = true }
let private pseudoSha512 = { Kind = AlgSha512; IsHmac = false; Reusable = false; ChainMode = ModeCbc; IsPseudo = true }
let private pseudoRng = { Kind = AlgRng; IsHmac = false; Reusable = false; ChainMode = ModeCbc; IsPseudo = true }
let private pseudoHmacSha1 = { Kind = AlgSha1; IsHmac = true; Reusable = false; ChainMode = ModeCbc; IsPseudo = true }
let private pseudoHmacSha256 = { Kind = AlgSha256; IsHmac = true; Reusable = false; ChainMode = ModeCbc; IsPseudo = true }
let private pseudoHmacSha384 = { Kind = AlgSha384; IsHmac = true; Reusable = false; ChainMode = ModeCbc; IsPseudo = true }
let private pseudoHmacSha512 = { Kind = AlgSha512; IsHmac = true; Reusable = false; ChainMode = ModeCbc; IsPseudo = true }
let private pseudoAesCbc = { Kind = AlgAes; IsHmac = false; Reusable = false; ChainMode = ModeCbc; IsPseudo = true }
let private pseudoAesEcb = { Kind = AlgAes; IsHmac = false; Reusable = false; ChainMode = ModeEcb; IsPseudo = true }
let private pseudoAesGcm = { Kind = AlgAes; IsHmac = false; Reusable = false; ChainMode = ModeGcm; IsPseudo = true }
let private pseudoPbkdf2 = { Kind = AlgPbkdf2; IsHmac = false; Reusable = false; ChainMode = ModeCbc; IsPseudo = true }

let private tryPseudoAlg (h: int64) : AlgObj option =
    if h = 0x00000031L then Some pseudoSha1
    elif h = 0x00000041L then Some pseudoSha256
    elif h = 0x00000051L then Some pseudoSha384
    elif h = 0x00000061L then Some pseudoSha512
    elif h = 0x00000081L then Some pseudoRng
    elif h = 0x000000A1L then Some pseudoHmacSha1
    elif h = 0x000000B1L then Some pseudoHmacSha256
    elif h = 0x000000C1L then Some pseudoHmacSha384
    elif h = 0x000000D1L then Some pseudoHmacSha512
    elif h = 0x000001A1L then Some pseudoAesCbc
    elif h = 0x000001B1L then Some pseudoAesEcb
    elif h = 0x000001E1L then Some pseudoAesGcm
    elif h = 0x00000331L then Some pseudoPbkdf2
    else None

// ---- generational handle table ----------------------------------------------

[<Literal>]
let private MaxHandles = 1024

[<Literal>]
let private KindTagAlg = 1L
[<Literal>]
let private KindTagHash = 2L
[<Literal>]
let private KindTagKey = 3L

let private handleSlots : HandleEntry[] = Array.create MaxHandles SlotEmpty
let private handleTags : int64[] = Array.zeroCreate MaxHandles
let mutable private nextGen = 0x100L

let private allocHandle (kindTag: int64) (entry: HandleEntry) : int64 =
    let mutable slot = -1
    let mutable i = 0
    while i < MaxHandles && slot < 0 do
        if handleTags.[i] = 0L then slot <- i
        i <- i + 1
    if slot < 0 then 0L
    else
        let gen = nextGen
        nextGen <- gen + 1L
        let handle = (gen <<< 16) ||| (kindTag <<< 12) ||| int64 slot
        handleSlots.[slot] <- entry
        handleTags.[slot] <- handle
        handle

let private slotOfHandle (handle: int64) : int =
    if handle < 0x00010000L then -1
    else
        let slot = int (handle &&& 0xFFFL)
        if slot >= 0 && slot < MaxHandles && handleTags.[slot] = handle then slot
        else -1

let private lookupEntry (handle: int64) : HandleEntry =
    match tryPseudoAlg handle with
    | Some a -> SlotAlg a
    | None ->
        let slot = slotOfHandle handle
        if slot < 0 then SlotEmpty else handleSlots.[slot]

let private lookupAlg (handle: int64) : AlgObj option =
    match lookupEntry handle with
    | SlotAlg a -> Some a
    | _ -> None

let private lookupHash (handle: int64) : HashObj option =
    match lookupEntry handle with
    | SlotHash h -> Some h
    | _ -> None

let private lookupKey (handle: int64) : KeyObj option =
    match lookupEntry handle with
    | SlotKey k -> Some k
    | _ -> None

// ---- property output helpers ------------------------------------------------

let private writePropDword (pbOutput: int64) (cbOutput: int64) (pcbResult: int64) (value: int64) : int64 =
    ptrWrite32 pcbResult 4
    if pbOutput = 0L then
        if cbOutput = 0L then StatusSuccess else StatusInvalidParameter
    elif cbOutput < 4L then StatusBufferTooSmall
    else
        ptrWrite32 pbOutput (int value)
        StatusSuccess

let private writePropString (pbOutput: int64) (cbOutput: int64) (pcbResult: int64) (text: string) : int64 =
    let need = utf16ZBytes text
    ptrWrite32 pcbResult (int need)
    if pbOutput = 0L then
        if cbOutput = 0L then StatusSuccess else StatusInvalidParameter
    elif cbOutput < need then StatusBufferTooSmall
    else
        writeUtf16Z pbOutput text
        StatusSuccess

let private writePropLengths (pbOutput: int64) (cbOutput: int64) (pcbResult: int64)
                             (minLen: int) (maxLen: int) (incLen: int) : int64 =
    ptrWrite32 pcbResult 12
    if pbOutput = 0L then
        if cbOutput = 0L then StatusSuccess else StatusInvalidParameter
    elif cbOutput < 12L then StatusBufferTooSmall
    else
        ptrWrite32 pbOutput minLen
        ptrWrite32 (pbOutput + 4L) maxLen
        ptrWrite32 (pbOutput + 8L) incLen
        StatusSuccess

// ---- DRBG fallback & entropy mixing -----------------------------------------

let private drbgMix (scratch: int64) (extraPtr: int64) (extraLen: int64) : unit =
    let feat = getFeat ()
    let state = scratch + ScratchDrbg
    let tmp = scratch + ScratchDrbgOut
    // Seed material: state[0..39] || rdtsc || optional RDRAND/RDSEED
    let tsc = cpuRdtsc ()
    ptrWrite64 (state + 40L) tsc
    let mutable hw = 0L
    if (feat &&& FeatRdseed) <> 0L then
        if cryptoRandFill (state + 48L) 16L 1L = 1L then hw <- 1L
    if hw = 0L && (feat &&& FeatRdrand) <> 0L then
        if cryptoRandFill (state + 48L) 16L 0L = 1L then hw <- 1L
    if hw = 0L then
        ptrWrite64 (state + 48L) (cpuRdtsc () ^^^ 0x9E3779B97F4A7C15L)
        ptrWrite64 (state + 56L) (tsc * 0x517CC1B727220A95L)
    if extraPtr <> 0L && extraLen > 0L then
        let _ = cryptoHash 3L tmp extraPtr extraLen feat
        let mutable i = 0L
        while i < 32L do
            ptrWrite64 (state + i) (ptrRead64 (state + i) ^^^ ptrRead64 (tmp + i))
            i <- i + 8L
    let _ = cryptoHash 3L tmp state 64L feat
    copyMem state tmp 32L
    ptrWrite64 (state + 32L) (ptrRead64 (state + 32L) + 1L)
    zeroMem tmp 64L
    drbgSeeded <- true

let private drbgGenerate (pbBuffer: int64) (cbBuffer: int64) (mixCaller: bool) : int64 =
    let scratch = getScratch ()
    if scratch = 0L then StatusNoMemory
    else
        let feat = getFeat ()
        if not drbgSeeded || mixCaller then
            drbgMix scratch (if mixCaller then pbBuffer else 0L) (if mixCaller then cbBuffer else 0L)
        let state = scratch + ScratchDrbg
        let block = scratch + ScratchDrbgOut
        let mutable off = 0L
        while off < cbBuffer do
            let ctr = ptrRead64 (state + 32L) + 1L
            ptrWrite64 (state + 32L) ctr
            let _ = cryptoHash 3L block state 40L feat
            let rem = cbBuffer - off
            let take = if rem < 32L then rem else 32L
            copyMem (pbBuffer + off) block take
            off <- off + take
        // Backtracking resistance: ratchet key
        ptrWrite64 (state + 32L) (ptrRead64 (state + 32L) + 1L)
        let _ = cryptoHash 3L block state 40L feat
        copyMem state block 32L
        zeroMem block 64L
        StatusSuccess

// ---- algorithm provider exports ---------------------------------------------

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptOpenAlgorithmProvider")>]
let bcryptOpenAlgorithmProvider (phAlgorithm: int64) (pszAlgId: int64) (pszImplementation: int64) (dwFlags: int64) : int64 =
    let flags = u32 dwFlags
    if phAlgorithm = 0L || pszAlgId = 0L then StatusInvalidParameter
    elif pszImplementation <> 0L && not (wcsEqualsIgnoreCase pszImplementation "Microsoft Primitive Provider") then
        StatusNotFound
    else
        let allowedFlags = FlagHmac ||| FlagHashReusable
        if (flags &&& ~~~allowedFlags) <> 0L then StatusInvalidParameter
        else
            let kindOpt =
                if wcsEqualsIgnoreCase pszAlgId "SHA1" then Some AlgSha1
                elif wcsEqualsIgnoreCase pszAlgId "SHA256" then Some AlgSha256
                elif wcsEqualsIgnoreCase pszAlgId "SHA384" then Some AlgSha384
                elif wcsEqualsIgnoreCase pszAlgId "SHA512" then Some AlgSha512
                elif wcsEqualsIgnoreCase pszAlgId "AES" then Some AlgAes
                elif wcsEqualsIgnoreCase pszAlgId "RNG" then Some AlgRng
                elif wcsEqualsIgnoreCase pszAlgId "PBKDF2" then Some AlgPbkdf2
                else None
            match kindOpt with
            | None -> StatusNotFound
            | Some kind ->
                let isHmac = (flags &&& FlagHmac) <> 0L
                let reusable = (flags &&& FlagHashReusable) <> 0L
                if (isHmac || reusable) && not (isHashKind kind) then StatusInvalidParameter
                else
                    let alg =
                        { Kind = kind
                          IsHmac = isHmac
                          Reusable = reusable
                          ChainMode = ModeCbc
                          IsPseudo = false }
                    let h = allocHandle KindTagAlg (SlotAlg alg)
                    if h = 0L then StatusNoMemory
                    else
                        ptrWrite64 phAlgorithm h
                        StatusSuccess

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptCloseAlgorithmProvider")>]
let bcryptCloseAlgorithmProvider (hAlgorithm: int64) (dwFlags: int64) : int64 =
    if u32 dwFlags <> 0L then StatusInvalidParameter
    else
        match tryPseudoAlg hAlgorithm with
        | Some _ -> StatusSuccess // Closing a Win10 pseudo-handle is a safe no-op.
        | None ->
            let slot = slotOfHandle hAlgorithm
            if slot < 0 then StatusInvalidHandle
            else
                match handleSlots.[slot] with
                | SlotAlg _ ->
                    handleSlots.[slot] <- SlotEmpty
                    handleTags.[slot] <- 0L
                    StatusSuccess
                | _ -> StatusInvalidHandle

// ---- property exports -------------------------------------------------------

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptGetProperty")>]
let bcryptGetProperty (hObject: int64) (pszProperty: int64) (pbOutput: int64) (cbOutput: int64)
                      (pcbResult: int64) (dwFlags: int64) : int64 =
    let outLen = u32 cbOutput
    if pszProperty = 0L || pcbResult = 0L || u32 dwFlags <> 0L then StatusInvalidParameter
    else
        match lookupEntry hObject with
        | SlotEmpty -> StatusInvalidHandle
        | SlotAlg alg ->
            if wcsEqualsIgnoreCase pszProperty "AlgorithmName" then
                writePropString pbOutput outLen pcbResult (algNameOf alg.Kind)
            elif wcsEqualsIgnoreCase pszProperty "ObjectLength" then
                if isHashKind alg.Kind then
                    writePropDword pbOutput outLen pcbResult (if alg.IsHmac then HmacCtxSize else HashCtxSize)
                elif alg.Kind = AlgAes then
                    writePropDword pbOutput outLen pcbResult AesCtxSize
                else StatusNotSupported
            elif wcsEqualsIgnoreCase pszProperty "HashDigestLength" then
                if isHashKind alg.Kind then
                    writePropDword pbOutput outLen pcbResult (hashDigestLenOf alg.Kind)
                else StatusNotSupported
            elif wcsEqualsIgnoreCase pszProperty "HashBlockLength" then
                if isHashKind alg.Kind then
                    writePropDword pbOutput outLen pcbResult (hashBlockLenOf alg.Kind)
                else StatusNotSupported
            elif wcsEqualsIgnoreCase pszProperty "BlockLength" then
                if alg.Kind = AlgAes then writePropDword pbOutput outLen pcbResult 16L
                elif isHashKind alg.Kind then writePropDword pbOutput outLen pcbResult (hashBlockLenOf alg.Kind)
                else StatusNotSupported
            elif wcsEqualsIgnoreCase pszProperty "ChainingMode" then
                if alg.Kind = AlgAes then
                    writePropString pbOutput outLen pcbResult (chainModeNameOf alg.ChainMode)
                else StatusNotSupported
            elif wcsEqualsIgnoreCase pszProperty "AuthTagLength" then
                if alg.Kind = AlgAes && alg.ChainMode = ModeGcm then
                    writePropLengths pbOutput outLen pcbResult 12 16 1
                else StatusNotSupported
            elif wcsEqualsIgnoreCase pszProperty "KeyLength" then
                if alg.Kind = AlgAes then writePropDword pbOutput outLen pcbResult 256L
                else StatusNotSupported
            elif wcsEqualsIgnoreCase pszProperty "KeyLengths" then
                if alg.Kind = AlgAes then writePropLengths pbOutput outLen pcbResult 128 256 64
                else StatusNotSupported
            elif wcsEqualsIgnoreCase pszProperty "IsKeyedHash" then
                if isHashKind alg.Kind then writePropDword pbOutput outLen pcbResult (if alg.IsHmac then 1L else 0L)
                else StatusNotSupported
            elif wcsEqualsIgnoreCase pszProperty "IsReusableHash" then
                if isHashKind alg.Kind then writePropDword pbOutput outLen pcbResult (if alg.Reusable then 1L else 0L)
                else StatusNotSupported
            else StatusNotSupported
        | SlotHash h ->
            if wcsEqualsIgnoreCase pszProperty "HashDigestLength" then
                writePropDword pbOutput outLen pcbResult h.DigestLen
            elif wcsEqualsIgnoreCase pszProperty "ObjectLength" then
                writePropDword pbOutput outLen pcbResult h.StateBytes
            elif wcsEqualsIgnoreCase pszProperty "IsKeyedHash" then
                writePropDword pbOutput outLen pcbResult (if h.IsHmac then 1L else 0L)
            elif wcsEqualsIgnoreCase pszProperty "IsReusableHash" then
                writePropDword pbOutput outLen pcbResult (if h.Reusable then 1L else 0L)
            else StatusNotSupported
        | SlotKey k ->
            if wcsEqualsIgnoreCase pszProperty "KeyLength" || wcsEqualsIgnoreCase pszProperty "KeyStrength" then
                writePropDword pbOutput outLen pcbResult (k.KeyBytes * 8L)
            elif wcsEqualsIgnoreCase pszProperty "BlockLength" then
                writePropDword pbOutput outLen pcbResult 16L
            elif wcsEqualsIgnoreCase pszProperty "ObjectLength" then
                writePropDword pbOutput outLen pcbResult AesCtxSize
            elif wcsEqualsIgnoreCase pszProperty "ChainingMode" then
                writePropString pbOutput outLen pcbResult (chainModeNameOf k.ChainMode)
            elif wcsEqualsIgnoreCase pszProperty "AuthTagLength" then
                if k.ChainMode = ModeGcm then writePropLengths pbOutput outLen pcbResult 12 16 1
                else StatusNotSupported
            else StatusNotSupported

let private parseChainMode (pbInput: int64) (cbInput: int64) : ChainMode option =
    if wcsBufEquals pbInput cbInput "ChainingModeCBC" then Some ModeCbc
    elif wcsBufEquals pbInput cbInput "ChainingModeGCM" then Some ModeGcm
    elif wcsBufEquals pbInput cbInput "ChainingModeECB" then Some ModeEcb
    else None

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptSetProperty")>]
let bcryptSetProperty (hObject: int64) (pszProperty: int64) (pbInput: int64) (cbInput: int64) (dwFlags: int64) : int64 =
    let inLen = u32 cbInput
    if pszProperty = 0L || pbInput = 0L || inLen = 0L || u32 dwFlags <> 0L then StatusInvalidParameter
    else
        match lookupEntry hObject with
        | SlotEmpty -> StatusInvalidHandle
        | SlotAlg alg ->
            if alg.IsPseudo then StatusInvalidHandle
            elif alg.Kind = AlgAes && wcsEqualsIgnoreCase pszProperty "ChainingMode" then
                match parseChainMode pbInput inLen with
                | Some mode ->
                    alg.ChainMode <- mode
                    StatusSuccess
                | None -> StatusNotSupported
            else StatusNotSupported
        | SlotKey k ->
            if wcsEqualsIgnoreCase pszProperty "ChainingMode" then
                match parseChainMode pbInput inLen with
                | Some mode ->
                    k.ChainMode <- mode
                    StatusSuccess
                | None -> StatusNotSupported
            else StatusNotSupported
        | SlotHash _ -> StatusNotSupported

// ---- hash & HMAC exports ----------------------------------------------------

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptCreateHash")>]
let bcryptCreateHash (hAlgorithm: int64) (phHash: int64) (pbHashObject: int64) (cbHashObject: int64)
                     (pbSecret: int64) (cbSecret: int64) (dwFlags: int64) : int64 =
    let objLen = u32 cbHashObject
    let secLen = u32 cbSecret
    let flags = u32 dwFlags
    if phHash = 0L || (flags &&& ~~~FlagHashReusable) <> 0L then StatusInvalidParameter
    elif secLen > 0L && pbSecret = 0L then StatusInvalidParameter
    else
        match lookupAlg hAlgorithm with
        | None -> StatusInvalidHandle
        | Some alg when not (isHashKind alg.Kind) -> StatusInvalidHandle
        | Some alg ->
            if not alg.IsHmac && secLen > 0L then StatusInvalidParameter
            else
                let stateBytes = if alg.IsHmac then HmacCtxSize else HashCtxSize
                if pbHashObject <> 0L && objLen < stateBytes then StatusBufferTooSmall
                else
                    let algId = hashAlgIdOf alg.Kind
                    let digestLen = hashDigestLenOf alg.Kind
                    let reusable = alg.Reusable || ((flags &&& FlagHashReusable) <> 0L)
                    let statePtr = allocNative stateBytes
                    if statePtr = 0L then StatusNoMemory
                    else
                        let initPtr = if reusable then allocNative stateBytes else 0L
                        if reusable && initPtr = 0L then
                            freeNative statePtr stateBytes
                            StatusNoMemory
                        else
                            let scratch = getScratch ()
                            if scratch = 0L then
                                freeNative statePtr stateBytes
                                if initPtr <> 0L then freeNative initPtr stateBytes
                                StatusNoMemory
                            else
                                let feat = getFeat ()
                                let initRet =
                                    if alg.IsHmac then
                                        let keyPtr = if pbSecret <> 0L then pbSecret else scratch + ScratchEmpty
                                        cryptoHmacInit statePtr algId keyPtr secLen feat
                                    else
                                        cryptoHashInit statePtr algId
                                if initRet <> digestLen then
                                    freeNative statePtr stateBytes
                                    if initPtr <> 0L then freeNative initPtr stateBytes
                                    StatusInvalidParameter
                                else
                                    if initPtr <> 0L then copyMem initPtr statePtr stateBytes
                                    let obj =
                                        { AlgId = algId
                                          IsHmac = alg.IsHmac
                                          Reusable = reusable
                                          DigestLen = digestLen
                                          StateBytes = stateBytes
                                          StatePtr = statePtr
                                          InitPtr = initPtr
                                          Finalized = false }
                                    let h = allocHandle KindTagHash (SlotHash obj)
                                    if h = 0L then
                                        freeNative statePtr stateBytes
                                        if initPtr <> 0L then freeNative initPtr stateBytes
                                        StatusNoMemory
                                    else
                                        ptrWrite64 phHash h
                                        StatusSuccess

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptHashData")>]
let bcryptHashData (hHash: int64) (pbInput: int64) (cbInput: int64) (dwFlags: int64) : int64 =
    let inLen = u32 cbInput
    if u32 dwFlags <> 0L || (inLen > 0L && pbInput = 0L) then StatusInvalidParameter
    else
        match lookupHash hHash with
        | None -> StatusInvalidHandle
        | Some h when h.Finalized -> StatusInvalidHandle
        | Some h ->
            if inLen > 0L then
                let feat = getFeat ()
                if h.IsHmac then
                    let _ = cryptoHmacUpdate h.StatePtr pbInput inLen feat
                    ()
                else
                    let _ = cryptoHashUpdate h.StatePtr pbInput inLen feat
                    ()
            StatusSuccess

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptFinishHash")>]
let bcryptFinishHash (hHash: int64) (pbOutput: int64) (cbOutput: int64) (dwFlags: int64) : int64 =
    let outLen = u32 cbOutput
    if u32 dwFlags <> 0L || pbOutput = 0L then StatusInvalidParameter
    else
        match lookupHash hHash with
        | None -> StatusInvalidHandle
        | Some h when h.Finalized -> StatusInvalidHandle
        | Some h ->
            if outLen <> h.DigestLen then StatusInvalidBufferSize
            else
                let feat = getFeat ()
                let written =
                    if h.IsHmac then cryptoHmacFinal h.StatePtr pbOutput feat
                    else cryptoHashFinal h.StatePtr pbOutput feat
                if written <> h.DigestLen then StatusInvalidParameter
                else
                    if h.Reusable && h.InitPtr <> 0L then
                        copyMem h.StatePtr h.InitPtr h.StateBytes
                    else
                        zeroMem h.StatePtr h.StateBytes
                        h.Finalized <- true
                    StatusSuccess

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptDuplicateHash")>]
let bcryptDuplicateHash (hHash: int64) (phNewHash: int64) (pbHashObject: int64) (cbHashObject: int64) (dwFlags: int64) : int64 =
    let objLen = u32 cbHashObject
    if phNewHash = 0L || u32 dwFlags <> 0L then StatusInvalidParameter
    else
        match lookupHash hHash with
        | None -> StatusInvalidHandle
        | Some src when src.Finalized -> StatusInvalidHandle
        | Some src ->
            if pbHashObject <> 0L && objLen < src.StateBytes then StatusBufferTooSmall
            else
                let dstPtr = allocNative src.StateBytes
                if dstPtr = 0L then StatusNoMemory
                else
                    let dstInit = if src.Reusable && src.InitPtr <> 0L then allocNative src.StateBytes else 0L
                    if src.Reusable && src.InitPtr <> 0L && dstInit = 0L then
                        freeNative dstPtr src.StateBytes
                        StatusNoMemory
                    else
                        // Re-validate src after allocNative (which releases the managed lock).
                        match lookupHash hHash with
                        | Some srcNow when not srcNow.Finalized ->
                            copyMem dstPtr srcNow.StatePtr srcNow.StateBytes
                            if dstInit <> 0L then copyMem dstInit srcNow.InitPtr srcNow.StateBytes
                            let dup =
                                { AlgId = srcNow.AlgId
                                  IsHmac = srcNow.IsHmac
                                  Reusable = srcNow.Reusable
                                  DigestLen = srcNow.DigestLen
                                  StateBytes = srcNow.StateBytes
                                  StatePtr = dstPtr
                                  InitPtr = dstInit
                                  Finalized = false }
                            let nh = allocHandle KindTagHash (SlotHash dup)
                            if nh = 0L then
                                freeNative dstPtr srcNow.StateBytes
                                if dstInit <> 0L then freeNative dstInit srcNow.StateBytes
                                StatusNoMemory
                            else
                                ptrWrite64 phNewHash nh
                                StatusSuccess
                        | _ ->
                            freeNative dstPtr src.StateBytes
                            if dstInit <> 0L then freeNative dstInit src.StateBytes
                            StatusInvalidHandle

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptDestroyHash")>]
let bcryptDestroyHash (hHash: int64) : int64 =
    let slot = slotOfHandle hHash
    if slot < 0 then StatusInvalidHandle
    else
        match handleSlots.[slot] with
        | SlotHash h ->
            handleSlots.[slot] <- SlotEmpty
            handleTags.[slot] <- 0L
            freeNative h.StatePtr h.StateBytes
            if h.InitPtr <> 0L then freeNative h.InitPtr h.StateBytes
            StatusSuccess
        | _ -> StatusInvalidHandle

/// Win10+ one-shot hash / HMAC: BCryptHash(hAlgorithm, pbSecret, cbSecret, pbInput, cbInput, pbOutput, cbOutput).
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptHash")>]
let bcryptHash (hAlgorithm: int64) (pbSecret: int64) (cbSecret: int64)
               (pbInput: int64) (cbInput: int64) (pbOutput: int64) (cbOutput: int64) : int64 =
    let secLen = u32 cbSecret
    let inLen = u32 cbInput
    let outLen = u32 cbOutput
    if pbOutput = 0L || (secLen > 0L && pbSecret = 0L) || (inLen > 0L && pbInput = 0L) then
        StatusInvalidParameter
    else
        match lookupAlg hAlgorithm with
        | None -> StatusInvalidHandle
        | Some alg when not (isHashKind alg.Kind) -> StatusInvalidHandle
        | Some alg ->
            let digestLen = hashDigestLenOf alg.Kind
            if outLen <> digestLen then StatusInvalidBufferSize
            elif not alg.IsHmac && secLen > 0L then StatusInvalidParameter
            else
                let scratch = getScratch ()
                if scratch = 0L then StatusNoMemory
                else
                    let algId = hashAlgIdOf alg.Kind
                    let feat = getFeat ()
                    let inPtr = if pbInput <> 0L then pbInput else scratch + ScratchEmpty
                    let written =
                        if alg.IsHmac then
                            let keyPtr = if pbSecret <> 0L then pbSecret else scratch + ScratchEmpty
                            cryptoHmac algId pbOutput keyPtr secLen inPtr inLen feat
                        else
                            cryptoHash algId pbOutput inPtr inLen feat
                    if written = digestLen then StatusSuccess else StatusInvalidParameter

// ---- symmetric AES key & cipher exports -------------------------------------

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptGenerateSymmetricKey")>]
let bcryptGenerateSymmetricKey (hAlgorithm: int64) (phKey: int64) (pbKeyObject: int64) (cbKeyObject: int64)
                               (pbSecret: int64) (cbSecret: int64) (dwFlags: int64) : int64 =
    let objLen = u32 cbKeyObject
    let keyLen = u32 cbSecret
    if phKey = 0L || pbSecret = 0L || u32 dwFlags <> 0L then StatusInvalidParameter
    else
        match lookupAlg hAlgorithm with
        | None -> StatusInvalidHandle
        | Some alg when alg.Kind <> AlgAes -> StatusInvalidHandle
        | Some alg ->
            if keyLen <> 16L && keyLen <> 24L && keyLen <> 32L then StatusInvalidParameter
            elif pbKeyObject <> 0L && objLen < AesCtxSize then StatusBufferTooSmall
            else
                let ctxPtr = allocNative AesCtxSize
                if ctxPtr = 0L then StatusNoMemory
                else
                    let feat = getFeat ()
                    let rounds = cryptoAesInit ctxPtr pbSecret keyLen feat
                    let expectedRounds = 6L + (keyLen >>> 2)
                    if rounds <> expectedRounds then
                        freeNative ctxPtr AesCtxSize
                        StatusInvalidParameter
                    else
                        let keyObj =
                            { KeyBytes = keyLen
                              ChainMode = alg.ChainMode
                              CtxPtr = ctxPtr }
                        let kh = allocHandle KindTagKey (SlotKey keyObj)
                        if kh = 0L then
                            freeNative ctxPtr AesCtxSize
                            StatusNoMemory
                        else
                            ptrWrite64 phKey kh
                            StatusSuccess

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptDuplicateKey")>]
let bcryptDuplicateKey (hKey: int64) (phNewKey: int64) (pbKeyObject: int64) (cbKeyObject: int64) (dwFlags: int64) : int64 =
    let objLen = u32 cbKeyObject
    if phNewKey = 0L || u32 dwFlags <> 0L then StatusInvalidParameter
    else
        match lookupKey hKey with
        | None -> StatusInvalidHandle
        | Some src ->
            if pbKeyObject <> 0L && objLen < AesCtxSize then StatusBufferTooSmall
            else
                let dstPtr = allocNative AesCtxSize
                if dstPtr = 0L then StatusNoMemory
                else
                    match lookupKey hKey with
                    | Some srcNow ->
                        copyMem dstPtr srcNow.CtxPtr AesCtxSize
                        let dup =
                            { KeyBytes = srcNow.KeyBytes
                              ChainMode = srcNow.ChainMode
                              CtxPtr = dstPtr }
                        let nh = allocHandle KindTagKey (SlotKey dup)
                        if nh = 0L then
                            freeNative dstPtr AesCtxSize
                            StatusNoMemory
                        else
                            ptrWrite64 phNewKey nh
                            StatusSuccess
                    | None ->
                        freeNative dstPtr AesCtxSize
                        StatusInvalidHandle

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptDestroyKey")>]
let bcryptDestroyKey (hKey: int64) : int64 =
    let slot = slotOfHandle hKey
    if slot < 0 then StatusInvalidHandle
    else
        match handleSlots.[slot] with
        | SlotKey k ->
            handleSlots.[slot] <- SlotEmpty
            handleTags.[slot] <- 0L
            freeNative k.CtxPtr AesCtxSize
            StatusSuccess
        | _ -> StatusInvalidHandle

/// Constant-time PKCS#7 padding check on a 16-byte decrypted block at `blkPtr`.
/// Returns padLen (1..16) if valid, or 0 if invalid.
let private checkPkcs7Block (blkPtr: int64) : int =
    let pad = readU8 (blkPtr + 15L)
    let validRange = if pad >= 1 && pad <= 16 then 1 else 0
    let mutable diff = 0
    let mutable i = 0
    while i < 16 do
        let b = readU8 (blkPtr + int64 i)
        // Constant-time mask: -1 (all ones) if i >= 16 - pad, else 0.
        let d = (16 - pad) - 1 - i
        let inPad = -((d >>> 31) &&& 1)
        diff <- diff ||| ((b ^^^ pad) &&& inPad)
        i <- i + 1
    if validRange = 1 && diff = 0 then pad else 0

let private aesGcmOp (decrypt: bool) (k: KeyObj) (pbInput: int64) (inLen: int64) (pPaddingInfo: int64)
                     (pbOutput: int64) (outLen: int64) (pcbResult: int64) (flags: int64) : int64 =
    if flags <> 0L || pPaddingInfo = 0L then StatusInvalidParameter
    else
        let cbSize = readU32 (pPaddingInfo + AuthInfoCbSize)
        let ver = readU32 (pPaddingInfo + AuthInfoDwVersion)
        let authFlags = readU32 (pPaddingInfo + AuthInfoDwFlags)
        if cbSize < AuthInfoMinSize || ver <> AuthInfoVersion then StatusInvalidParameter
        elif authFlags <> 0L then StatusNotSupported
        else
            let pbNonce = ptrRead64 (pPaddingInfo + AuthInfoPbNonce)
            let cbNonce = readU32 (pPaddingInfo + AuthInfoCbNonce)
            let pbAuth = ptrRead64 (pPaddingInfo + AuthInfoPbAuthData)
            let cbAuth = readU32 (pPaddingInfo + AuthInfoCbAuthData)
            let pbTag = ptrRead64 (pPaddingInfo + AuthInfoPbTag)
            let cbTag = readU32 (pPaddingInfo + AuthInfoCbTag)
            if pbNonce = 0L || cbNonce = 0L then StatusInvalidParameter
            elif pbTag = 0L || cbTag < 12L || cbTag > 16L then StatusInvalidParameter
            elif cbAuth > 0L && pbAuth = 0L then StatusInvalidParameter
            elif inLen > 0L && pbInput = 0L then StatusInvalidParameter
            else
                ptrWrite32 pcbResult (int inLen)
                if pbOutput = 0L then
                    if outLen = 0L then StatusSuccess else StatusInvalidParameter
                elif outLen < inLen then StatusBufferTooSmall
                else
                    let scratch = getScratch ()
                    if scratch = 0L then StatusNoMemory
                    else
                        let emptyBuf = scratch + ScratchEmpty
                        let aadPtr = if pbAuth <> 0L then pbAuth else emptyBuf
                        let inPtr = if pbInput <> 0L then pbInput else emptyBuf
                        let outPtr = if pbOutput <> 0L then pbOutput else emptyBuf
                        let feat = getFeat ()
                        let ok =
                            if decrypt then
                                cryptoAesGcmDecrypt k.CtxPtr pbNonce cbNonce aadPtr cbAuth inPtr outPtr inLen pbTag cbTag feat
                            else
                                cryptoAesGcmEncrypt k.CtxPtr pbNonce cbNonce aadPtr cbAuth inPtr outPtr inLen pbTag cbTag feat
                        if ok = 1L then StatusSuccess
                        elif decrypt then StatusAuthTagMismatch
                        else StatusInvalidParameter

let private aesCbcEncrypt (k: KeyObj) (pbInput: int64) (inLen: int64) (pbIV: int64) (cbIV: int64)
                          (pbOutput: int64) (outLen: int64) (pcbResult: int64) (flags: int64) : int64 =
    if (flags &&& ~~~FlagBlockPadding) <> 0L then StatusInvalidParameter
    elif pbIV <> 0L && cbIV <> 16L then StatusInvalidParameter
    elif inLen > 0L && pbInput = 0L then StatusInvalidParameter
    else
        let padded = (flags &&& FlagBlockPadding) <> 0L
        if not padded && (inLen &&& 15L) <> 0L then StatusInvalidBufferSize
        else
            let need = if padded then ((inLen >>> 4) + 1L) <<< 4 else inLen
            ptrWrite32 pcbResult (int need)
            if pbOutput = 0L then
                if outLen = 0L then StatusSuccess else StatusInvalidParameter
            elif outLen < need then StatusBufferTooSmall
            else
                let scratch = getScratch ()
                if scratch = 0L then StatusNoMemory
                else
                    let ivBuf = scratch + ScratchIv
                    let blkBuf = scratch + ScratchBlk
                    if pbIV <> 0L then copyMem ivBuf pbIV 16L else zeroMem ivBuf 16L
                    let fullBlocks = inLen >>> 4
                    let feat = getFeat ()
                    if fullBlocks > 0L then
                        let _ = cryptoAesCbcEncrypt k.CtxPtr ivBuf pbInput pbOutput fullBlocks feat
                        ()
                    if padded then
                        let rem = inLen &&& 15L
                        let padByte = int (16L - rem)
                        if rem > 0L then copyMem blkBuf (pbInput + (fullBlocks <<< 4)) rem
                        let mutable i = rem
                        while i < 16L do
                            ptrWrite8 (blkBuf + i) padByte
                            i <- i + 1L
                        let _ = cryptoAesCbcEncrypt k.CtxPtr ivBuf blkBuf (pbOutput + (fullBlocks <<< 4)) 1L feat
                        ()
                    if pbIV <> 0L then copyMem pbIV ivBuf 16L
                    zeroMem ivBuf 32L
                    StatusSuccess

let private aesCbcDecrypt (k: KeyObj) (pbInput: int64) (inLen: int64) (pbIV: int64) (cbIV: int64)
                          (pbOutput: int64) (outLen: int64) (pcbResult: int64) (flags: int64) : int64 =
    if (flags &&& ~~~FlagBlockPadding) <> 0L then StatusInvalidParameter
    elif pbIV <> 0L && cbIV <> 16L then StatusInvalidParameter
    elif (inLen &&& 15L) <> 0L then StatusInvalidBufferSize
    elif inLen > 0L && pbInput = 0L then StatusInvalidParameter
    else
        let padded = (flags &&& FlagBlockPadding) <> 0L
        if padded && inLen = 0L then StatusInvalidBufferSize
        elif pbOutput = 0L then
            ptrWrite32 pcbResult (int inLen)
            if outLen = 0L then StatusSuccess else StatusInvalidParameter
        else
            let scratch = getScratch ()
            if scratch = 0L then StatusNoMemory
            else
                let ivBuf = scratch + ScratchIv
                let blkBuf = scratch + ScratchBlk
                let savedBuf = scratch + ScratchSaved
                let feat = getFeat ()
                let totalBlocks = inLen >>> 4
                if not padded then
                    ptrWrite32 pcbResult (int inLen)
                    if outLen < inLen then StatusBufferTooSmall
                    else
                        if pbIV <> 0L then copyMem ivBuf pbIV 16L else zeroMem ivBuf 16L
                        if totalBlocks > 0L then
                            let _ = cryptoAesCbcDecrypt k.CtxPtr ivBuf pbInput pbOutput totalBlocks feat
                            ()
                        if pbIV <> 0L then copyMem pbIV ivBuf 16L
                        zeroMem ivBuf 48L
                        StatusSuccess
                else
                    // Decrypt the final block first to validate PKCS#7 padding and exact output length
                    // before writing anything to pbOutput.
                    let lastOff = (totalBlocks - 1L) <<< 4
                    copyMem savedBuf (pbInput + lastOff) 16L
                    if totalBlocks > 1L then
                        copyMem ivBuf (pbInput + lastOff - 16L) 16L
                    elif pbIV <> 0L then
                        copyMem ivBuf pbIV 16L
                    else
                        zeroMem ivBuf 16L
                    let _ = cryptoAesCbcDecrypt k.CtxPtr ivBuf (pbInput + lastOff) blkBuf 1L feat
                    let pad = checkPkcs7Block blkBuf
                    if pad = 0 then
                        zeroMem ivBuf 48L
                        StatusDataError
                    else
                        let plainLen = inLen - int64 pad
                        ptrWrite32 pcbResult (int plainLen)
                        if outLen < plainLen then
                            zeroMem ivBuf 48L
                            StatusBufferTooSmall
                        else
                            if totalBlocks > 1L then
                                if pbIV <> 0L then copyMem ivBuf pbIV 16L else zeroMem ivBuf 16L
                                let _ = cryptoAesCbcDecrypt k.CtxPtr ivBuf pbInput pbOutput (totalBlocks - 1L) feat
                                ()
                            let tailBytes = 16L - int64 pad
                            if tailBytes > 0L then
                                copyMem (pbOutput + lastOff) blkBuf tailBytes
                            if pbIV <> 0L then copyMem pbIV savedBuf 16L
                            zeroMem ivBuf 48L
                            StatusSuccess

let private aesEcbOp (decrypt: bool) (k: KeyObj) (pbInput: int64) (inLen: int64)
                     (pbOutput: int64) (outLen: int64) (pcbResult: int64) (flags: int64) : int64 =
    if flags <> 0L then StatusInvalidParameter
    elif (inLen &&& 15L) <> 0L then StatusInvalidBufferSize
    elif inLen > 0L && pbInput = 0L then StatusInvalidParameter
    else
        ptrWrite32 pcbResult (int inLen)
        if pbOutput = 0L then
            if outLen = 0L then StatusSuccess else StatusInvalidParameter
        elif outLen < inLen then StatusBufferTooSmall
        else
            let nblocks = inLen >>> 4
            if nblocks > 0L then
                let feat = getFeat ()
                if decrypt then
                    let _ = cryptoAesEcbDecrypt k.CtxPtr pbInput pbOutput nblocks feat
                    ()
                else
                    let _ = cryptoAesEcbEncrypt k.CtxPtr pbInput pbOutput nblocks feat
                    ()
            StatusSuccess

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptEncrypt")>]
let bcryptEncrypt (hKey: int64) (pbInput: int64) (cbInput: int64) (pPaddingInfo: int64)
                  (pbIV: int64) (cbIV: int64) (pbOutput: int64) (cbOutput: int64)
                  (pcbResult: int64) (dwFlags: int64) : int64 =
    let inLen = u32 cbInput
    let ivLen = u32 cbIV
    let outLen = u32 cbOutput
    let flags = u32 dwFlags
    if pcbResult = 0L then StatusInvalidParameter
    else
        match lookupKey hKey with
        | None -> StatusInvalidHandle
        | Some k ->
            match k.ChainMode with
            | ModeGcm -> aesGcmOp false k pbInput inLen pPaddingInfo pbOutput outLen pcbResult flags
            | ModeCbc -> aesCbcEncrypt k pbInput inLen pbIV ivLen pbOutput outLen pcbResult flags
            | ModeEcb -> aesEcbOp false k pbInput inLen pbOutput outLen pcbResult flags

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptDecrypt")>]
let bcryptDecrypt (hKey: int64) (pbInput: int64) (cbInput: int64) (pPaddingInfo: int64)
                  (pbIV: int64) (cbIV: int64) (pbOutput: int64) (cbOutput: int64)
                  (pcbResult: int64) (dwFlags: int64) : int64 =
    let inLen = u32 cbInput
    let ivLen = u32 cbIV
    let outLen = u32 cbOutput
    let flags = u32 dwFlags
    if pcbResult = 0L then StatusInvalidParameter
    else
        match lookupKey hKey with
        | None -> StatusInvalidHandle
        | Some k ->
            match k.ChainMode with
            | ModeGcm -> aesGcmOp true k pbInput inLen pPaddingInfo pbOutput outLen pcbResult flags
            | ModeCbc -> aesCbcDecrypt k pbInput inLen pbIV ivLen pbOutput outLen pcbResult flags
            | ModeEcb -> aesEcbOp true k pbInput inLen pbOutput outLen pcbResult flags

// ---- PBKDF2 key derivation --------------------------------------------------

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptDeriveKeyPBKDF2")>]
let bcryptDeriveKeyPBKDF2 (hPrf: int64) (pbPassword: int64) (cbPassword: int64)
                          (pbSalt: int64) (cbSalt: int64) (cIterations: int64)
                          (pbDerivedKey: int64) (cbDerivedKey: int64) (dwFlags: int64) : int64 =
    let passLen = u32 cbPassword
    let saltLen = u32 cbSalt
    let dkLen = u32 cbDerivedKey
    if u32 dwFlags <> 0L || cIterations < 1L || pbDerivedKey = 0L || dkLen = 0L then
        StatusInvalidParameter
    elif (passLen > 0L && pbPassword = 0L) || (saltLen > 0L && pbSalt = 0L) then
        StatusInvalidParameter
    else
        match lookupAlg hPrf with
        | None -> StatusInvalidHandle
        | Some alg when not (isHashKind alg.Kind) || not alg.IsHmac -> StatusInvalidHandle
        | Some alg ->
            let scratch = getScratch ()
            if scratch = 0L then StatusNoMemory
            else
                let emptyBuf = scratch + ScratchEmpty
                let pPtr = if pbPassword <> 0L then pbPassword else emptyBuf
                let sPtr = if pbSalt <> 0L then pbSalt else emptyBuf
                let algId = hashAlgIdOf alg.Kind
                let feat = getFeat ()
                let written = cryptoPbkdf2 algId pbDerivedKey dkLen pPtr passLen sPtr saltLen cIterations feat
                if written = dkLen then StatusSuccess else StatusInvalidParameter

// ---- CSPRNG & capability/test entropy hook ----------------------------------

/// Private rbt_nt.dll hook (not exported on bcrypt.dll): installs an entropy callback
/// `int64 (*hook)(void *pbBuffer, int64 cbBuffer)` returning 0 on success, or 0 to clear.
[<UnmanagedCallersOnly(EntryPoint = "rbt_bcrypt_set_entropy_hook")>]
let rbtBcryptSetEntropyHook (hookFn: int64) : int64 =
    entropyHookFn <- hookFn
    StatusSuccess

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptGenRandom")>]
let bcryptGenRandom (hAlgorithm: int64) (pbBuffer: int64) (cbBuffer: int64) (dwFlags: int64) : int64 =
    let bufLen = u32 cbBuffer
    let flags = u32 dwFlags
    let allowed = FlagRngUseEntropyInBuffer ||| FlagRngSystemPreferred
    if (flags &&& ~~~allowed) <> 0L then StatusInvalidParameter
    elif bufLen > 0L && pbBuffer = 0L then StatusInvalidParameter
    else
        let useSys = (flags &&& FlagRngSystemPreferred) <> 0L
        let validHandle =
            if useSys then hAlgorithm = 0L
            else
                match lookupAlg hAlgorithm with
                | Some alg when alg.Kind = AlgRng -> true
                | _ -> false
        if not validHandle then
            if useSys then StatusInvalidParameter else StatusInvalidHandle
        elif bufLen = 0L then StatusSuccess
        else
            let hook = entropyHookFn
            if hook <> 0L then
                callRaw2 hook pbBuffer bufLen
            else
                let mixCaller = (flags &&& FlagRngUseEntropyInBuffer) <> 0L
                let feat = getFeat ()
                if not mixCaller && (feat &&& FeatRdrand) <> 0L then
                    if cryptoRandFill pbBuffer bufLen 0L = 1L then StatusSuccess
                    else drbgGenerate pbBuffer bufLen false
                else
                    drbgGenerate pbBuffer bufLen mixCaller

// ---- misc CNG utility exports -----------------------------------------------

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptGetFipsAlgorithmMode")>]
let bcryptGetFipsAlgorithmMode (pfEnabled: int64) : int64 =
    if pfEnabled = 0L then StatusInvalidParameter
    else
        ptrWrite8 pfEnabled 0
        StatusSuccess

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BCryptFreeBuffer")>]
let bcryptFreeBuffer (pvBuffer: int64) : int64 =
    if pvBuffer <> 0L then
        let heap = winGetProcessHeap ()
        if heap <> 0L then
            let _ = winHeapFree heap 0L pvBuffer
            ()
    0L
