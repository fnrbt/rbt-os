/// Streaming SHA-256 for RBT code only: an adapter over the typed crypto.fs
/// wrappers (compiler intrinsics). Code that also runs on the host uses .NET
/// hashing there, under #if RBT ... #else.
///
/// A Context is valid only inside its withHash callback, belongs to one proc,
/// and can be finished once. Any other use raises.
module Sha256Stream

[<Literal>]
let DigestBytes = 32

// One 4 KiB buf: hash context, digest output, then the copy-in scratch, which
// is a whole number of 64-byte blocks.
let private outOff = 224<bytes>      // CRYPTO_HASH_CTX
let private scratchOff = 256<bytes>
let private bufBytes = 4096
let private scratchBytes = 3840

type Context = private {
    mutable Mem: KPtr
    Feat: int
    mutable Live: bool
}

let private absorb (ctx: Context) (data: byte[]) (offset: int) (count: int) : unit =
    let scratch = kAdd ctx.Mem scratchOff
    let mutable fed = 0
    while fed < count do
        let n = min scratchBytes (count - fed)
        // The array may move, so the intrinsic only ever sees the raw copy.
        kCopyArrayBytes scratch data (offset + fed) n
        // hash_update has no status: its return value is a leftover register.
        cryptoHashUpdateK ctx.Mem scratch n ctx.Feat |> ignore
        fed <- fed + n

/// The raw digest, or an empty array when the intrinsic reports a wrong length.
let private finalBytes (ctx: Context) : byte[] =
    let out = kAdd ctx.Mem outOff
    if cryptoHashFinalK ctx.Mem out ctx.Feat <> DigestBytes then [||]
    else
        let digest = Array.zeroCreate<byte> DigestBytes
        for i = 0 to DigestBytes - 1 do
            digest.[i] <- byte (kRd8 out (i * 1<bytes>))
        digest

/// Run `body` with a fresh context and release it exactly once, also when
/// `body` raises. Returns `unavailable`, without running `body`, when the
/// context cannot be allocated or initialized.
let withHash (unavailable: 'T) (body: Context -> 'T) : 'T =
    // Allocate the record first, so nothing can raise between buf and try.
    let ctx = { Mem = kptrNull; Feat = cryptoFeatures (); Live = false }
    let h = cryptoCtxNew bufBytes
    if bufRaw h = 0 then unavailable
    else
        try
            ctx.Mem <- bufAddrK h
            if kIsNull ctx.Mem || cryptoHashInitK ctx.Mem CRYPTO_SHA256 <> DigestBytes then unavailable
            else
                ctx.Live <- true
                body ctx
        finally
            ctx.Live <- false
            cryptoCtxFree h

let private requireLive (ctx: Context) : unit =
    if not ctx.Live then failwith "sha256: context is finished or released"

/// Absorb bytes.[offset .. offset + count - 1]. Raises on an invalid range.
let update (ctx: Context) (bytes: byte[]) (offset: int) (count: int) : unit =
    requireLive ctx
    if isNull bytes || offset < 0 || count < 0 || offset > bytes.Length - count then
        failwith "sha256: invalid byte range"
    if count > 0 then absorb ctx bytes offset count

let private hexDigit (n: int) : char =
    if n < 10 then char (48 + n) else char (87 + n)

/// Finish the context: 64 lowercase hex digits, or None if finalization failed.
let finishHex (ctx: Context) : string option =
    requireLive ctx
    ctx.Live <- false
    let digest = finalBytes ctx
    if digest.Length <> DigestBytes then None
    else
        let chars = Array.zeroCreate<char> (DigestBytes * 2)
        for i = 0 to DigestBytes - 1 do
            let b = int digest.[i]
            chars.[i * 2] <- hexDigit (b >>> 4)
            chars.[i * 2 + 1] <- hexDigit (b &&& 0xF)
        Some (System.String(chars))

/// Unwrap a digest for callers with no error channel; raises rather than ever
/// yielding a malformed digest.
let requireHex (digest: string option) : string =
    match digest with
    | Some hex -> hex
    | None -> failwith "sha256: hash unavailable"

/// One-shot lowercase hex digest of a whole (non-null) array.
let hashHex (data: byte[]) : string =
    if isNull data then failwith "sha256: null data"
    requireHex (withHash None (fun ctx ->
        update ctx data 0 data.Length
        finishHex ctx))
