/// AES-256-XTS over whole blocks: compiler intrinsics on RBT, OpenSSL on hosts.
/// XTS gives confidentiality only. It does not authenticate: tampering, block
/// replay and rollback are not detected.
module BlockXts

[<Literal>]
let KeyBytes = 64

/// One AES block, the smallest XTS data unit.
[<Literal>]
let MinBlockSize = 16

/// 2^20 AES blocks (16 MiB), the largest data unit XTS permits.
[<Literal>]
let MaxBlockSize = 16777216

[<Literal>]
let private TweakBytes = 16

/// Two different 32-byte halves (data key, tweak key). The comparison does not
/// depend on where the halves differ.
let validKey (key: byte[]) =
    if isNull key || key.Length <> KeyBytes then false
    else
        let mutable diff = 0
        for i = 0 to KeyBytes / 2 - 1 do
            diff <- diff ||| (int key.[i] ^^^ int key.[i + KeyBytes / 2])
        diff <> 0

/// Any byte count in range: both providers use ciphertext stealing for a size
/// that is not a multiple of 16.
let validBlockSize size = size >= MinBlockSize && size <= MaxBlockSize

let private tweakByte (sector: int64) i =
    if i < 8 then int ((sector >>> (8 * i)) &&& 0xFFL) else 0

let private validArgs blockSize (sector: int64) (src: byte[]) (dst: byte[]) =
    sector >= 0L && not (isNull src) && not (isNull dst)
    && src.Length >= blockSize && dst.Length >= blockSize

#if RBT
// One raw buf: data schedule, tweak schedule, tweak, then input and output.
// Key material never enters the GC heap here. The buf and the heap holding this
// record belong to one proc, and transform never yields to other code in it, so
// the scratch cannot be shared by two operations and needs no lock.
let private tweakCtxOff = 1536<bytes>    // CRYPTO_AES_CTX = 1472, rounded up
let private tweakOff = 3072<bytes>
let private keyOff = 3136<bytes>
let private dataOff = 4096<bytes>

// Space for one block, rounded up so that input and output are both aligned.
let private stride blockSize = (blockSize + 15) / 16 * 16

type Cipher = private {
    mutable Buf: BufH
    BlockSize: int
    Feat: int
}

/// None when the arguments are invalid or no context is available.
let create (key: byte[]) (blockSize: int) : Cipher option =
    if not (validKey key) || not (validBlockSize blockSize) then None
    else
        let feat = cryptoFeatures ()
        let h = cryptoCtxNew (4096 + 2 * stride blockSize)
        if bufRaw h = 0 then None
        else
            let mem = bufAddrK h
            let ready =
                if kIsNull mem then false
                else
                    let raw = kAdd mem keyOff
                    kCopyArrayBytes raw key 0 KeyBytes
                    let ok =
                        cryptoAesInitK mem raw 32<bytes> feat <> 0
                        && cryptoAesInitK (kAdd mem tweakCtxOff) (kAdd raw 32<bytes>) 32<bytes> feat <> 0
                    kZero raw 64<bytes>
                    ok
            if ready then Some { Buf = h; BlockSize = blockSize; Feat = feat }
            else
                cryptoCtxFree h
                None

let isOpen (c: Cipher) = bufRaw c.Buf <> 0

/// Transform one block. False when closed or failed, leaving dst unchanged.
let transform (c: Cipher) (decrypt: bool) (sector: int64) (src: byte[]) (dst: byte[]) : bool =
    let mem = if isOpen c then bufAddrK c.Buf else kptrNull
    if kIsNull mem || not (validArgs c.BlockSize sector src dst) then false
    else
        let n = c.BlockSize
        let tweak = kAdd mem tweakOff
        let inp = kAdd mem dataOff
        let out = kAdd inp (stride n * 1<bytes>)
        for i = 0 to TweakBytes - 1 do kWr8 tweak (i * 1<bytes>) (tweakByte sector i)
        kCopyArrayBytes inp src 0 n
        let run = if decrypt then cryptoAesXtsDecryptK else cryptoAesXtsEncryptK
        let ok = run mem (kAdd mem tweakCtxOff) tweak inp out n c.Feat = 1
        if ok then
            for i = 0 to n - 1 do dst.[i] <- byte (kRd8 out (i * 1<bytes>))
        kZero inp (2 * stride n * 1<bytes>)
        ok

/// Zero and release the key schedules. Idempotent.
let close (c: Cipher) : unit =
    let h = c.Buf
    c.Buf <- bufH 0
    cryptoCtxFree h
#else
open System.Runtime.InteropServices

module private Native =
    [<Literal>]
    let Lib = "libcrypto.so.3"

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint EVP_aes_256_xts()

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint EVP_CIPHER_CTX_new()

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern void EVP_CIPHER_CTX_free(nativeint ctx)

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern int EVP_CipherInit_ex(nativeint ctx, nativeint cipher, nativeint engine, byte[] key, byte[] iv, int enc)

    [<DllImport(Lib, CallingConvention = CallingConvention.Cdecl)>]
    extern int EVP_CipherUpdate(nativeint ctx, byte[] output, int& outputLength, byte[] input, int inputLength)

// Only OpenSSL holds the key after create. Gate guards both contexts, so close
// cannot free one while it is in use, and the scratch arrays, which are wiped
// before it is released.
type Cipher = private {
    Gate: obj
    Tweak: byte[]
    Scratch: byte[]
    mutable Enc: nativeint
    mutable Dec: nativeint
    BlockSize: int
}

let private newContext (key: byte[]) enc =
    let ctx = Native.EVP_CIPHER_CTX_new ()
    if ctx = 0n then 0n
    elif Native.EVP_CipherInit_ex (ctx, Native.EVP_aes_256_xts (), 0n, key, null, enc) = 1 then ctx
    else
        Native.EVP_CIPHER_CTX_free ctx
        0n

let isOpen (c: Cipher) = lock c.Gate (fun () -> c.Enc <> 0n)

/// Free both contexts, which also cleanses their key schedules. Idempotent.
let close (c: Cipher) : unit =
    lock c.Gate (fun () ->
        // EVP_CIPHER_CTX_free accepts NULL.
        if c.Enc <> 0n || c.Dec <> 0n then
            Native.EVP_CIPHER_CTX_free c.Enc
            Native.EVP_CIPHER_CTX_free c.Dec
            c.Enc <- 0n
            c.Dec <- 0n)

/// None when the arguments are invalid or OpenSSL 3 is unavailable.
let create (key: byte[]) (blockSize: int) : Cipher option =
    if not (validKey key) || not (validBlockSize blockSize) then None
    else
        try
            let tweak = Array.zeroCreate<byte> TweakBytes
            let scratch = Array.zeroCreate<byte> blockSize
            let c =
                { Gate = obj (); Tweak = tweak; Scratch = scratch
                  Enc = newContext key 1; Dec = newContext key 0; BlockSize = blockSize }
            if c.Enc <> 0n && c.Dec <> 0n then Some c
            else
                close c
                None
        with
        | :? System.DllNotFoundException
        | :? System.EntryPointNotFoundException
        | :? System.BadImageFormatException -> None

/// Transform one block. False when closed or failed, leaving dst unchanged.
let transform (c: Cipher) (decrypt: bool) (sector: int64) (src: byte[]) (dst: byte[]) : bool =
    if not (validArgs c.BlockSize sector src dst) then false
    else
        lock c.Gate (fun () ->
            let ctx = if decrypt then c.Dec else c.Enc
            if ctx = 0n then false
            else
                let n = c.BlockSize
                try
                    for i = 0 to TweakBytes - 1 do c.Tweak.[i] <- byte (tweakByte sector i)
                    let mutable written = 0
                    // Keep the key and direction, set a new tweak. One update is
                    // one XTS data unit, so there is no final step.
                    let ok =
                        Native.EVP_CipherInit_ex (ctx, 0n, 0n, null, c.Tweak, -1) = 1
                        && Native.EVP_CipherUpdate (ctx, c.Scratch, &written, src, n) = 1
                        && written = n
                    if ok then Array.blit c.Scratch 0 dst 0 n
                    ok
                finally
                    System.Array.Clear(c.Scratch, 0, n)
                    System.Array.Clear(c.Tweak, 0, TweakBytes))
#endif
