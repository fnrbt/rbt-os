module Blob

// ============================================================================
// Non-RAM-pinned read-only byte capability ("Blob/1").
//
// Callers hold an explicit Blob value backed by an on-demand reader (VFS range
// read, PackageStore block read, FrozenBuf sub-range, or RAM adapter). Nothing
// in Blob/1 forces an entire backing object into RAM: stat/size/slice never
// read payload bytes, read fetches only the requested [offset, offset + len)
// window, and digest streams in bounded 4 KiB chunks.
//
// Security boundary:
//   - Blob/1 is strictly read-only (no write/truncate/mutate operations).
//   - Blob/1 conveys ZERO code-signing or ring-0 native execution authority.
//     TrustedRbo / seal verification in Packages and Rbo remains strictly
//     separate from Blob/1.
//   - Revoking a parent Blob immediately invalidates all sliced descendants.
//     Backing stores also enforce their own lease/epoch revocation on every
//     stat, digest, and read call.
//
// Pure-F# core (zero System.* dependencies; identical on host FSI and
// rbtc --kernel --define ADDR64 --define RBT). Kernel FrozenBuf / KPtr /
// CapRpc helpers are gated under #if RBT.
// ============================================================================

[<Literal>]
let DigestAlgorithmSha256 = "sha256"

[<Literal>]
let DefaultChunkBytes = 4096

[<Literal>]
let MaxRpcReadBytes = 65536

[<Literal>]
let SafeRpcChunkBytes = 32768

type BlobError =
    | OutOfRange
    | InvalidArg
    | Revoked
    | NotFound
    | Denied
    | BackendError
    | Corrupt

type BlobResult<'T> =
    | Ok of 'T
    | Err of BlobError

type BlobStat = {
    Size: int64
    DigestHex: string
    ContentType: string
    ReadOnly: bool
}

type BlobDigest = {
    Algorithm: string
    Hex: string
}

type Blob = private {
    TotalSize: int64
    ContentType: string
    CachedDigest: string option
    ReadAtFn: int64 -> int -> BlobResult<byte[]>
    StatFn: unit -> BlobResult<BlobStat>
    DigestFn: (unit -> BlobResult<BlobDigest>) option
    mutable Revoked: bool
    Parent: Blob option
}

// ============================================================================
// Pure byte helpers & FIPS 180-4 SHA-256 (streaming, zero System.* deps)
// ============================================================================

let private copyBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
    let mutable i = 0
    while i < len do
        dst.[dstOff + i] <- src.[srcOff + i]
        i <- i + 1

let private cloneRange (src: byte[]) (offset: int) (len: int) : byte[] =
    let out = Array.zeroCreate<byte> len
    if len > 0 then
        copyBytes src offset out 0 len
    out

let private sha256K =
    [| 0x428a2f98u; 0x71374491u; 0xb5c0fbcfu; 0xe9b5dba5u; 0x3956c25bu; 0x59f111f1u; 0x923f82a4u; 0xab1c5ed5u
       0xd807aa98u; 0x12835b01u; 0x243185beu; 0x550c7dc3u; 0x72be5d74u; 0x80deb1feu; 0x9bdc06a7u; 0xc19bf174u
       0xe49b69c1u; 0xefbe4786u; 0x0fc19dc6u; 0x240ca1ccu; 0x2de92c6fu; 0x4a7484aau; 0x5cb0a9dcu; 0x76f988dau
       0x983e5152u; 0xa831c66du; 0xb00327c8u; 0xbf597fc7u; 0xc6e00bf3u; 0xd5a79147u; 0x06ca6351u; 0x14292967u
       0x27b70a85u; 0x2e1b2138u; 0x4d2c6dfcu; 0x53380d13u; 0x650a7354u; 0x766a0abbu; 0x81c2c92eu; 0x92722c85u
       0xa2bfe8a1u; 0xa81a664bu; 0xc24b8b70u; 0xc76c51a3u; 0xd192e819u; 0xd6990624u; 0xf40e3585u; 0x106aa070u
       0x19a4c116u; 0x1e376c08u; 0x2748774cu; 0x34b0bcb5u; 0x391c0cb3u; 0x4ed8aa4au; 0x5b9cca4fu; 0x682e6ff3u
       0x748f82eeu; 0x78a5636fu; 0x84c87814u; 0x8cc70208u; 0x90befffau; 0xa4506cebu; 0xbef9a3f7u; 0xc67178f2u |]

let private rotr32 (x: uint32) (n: int) : uint32 =
    (x >>> n) ||| (x <<< (32 - n))

let private hexDigit (n: int) : char =
    if n < 10 then char (48 + n)
    else char (87 + n)

type private Sha256Ctx = {
    mutable H0: uint32
    mutable H1: uint32
    mutable H2: uint32
    mutable H3: uint32
    mutable H4: uint32
    mutable H5: uint32
    mutable H6: uint32
    mutable H7: uint32
    Buf: byte[]
    mutable BufLen: int
    mutable TotalBytes: int64
    W: uint32[]
}

let private sha256Init () : Sha256Ctx =
    { H0 = 0x6a09e667u
      H1 = 0xbb67ae85u
      H2 = 0x3c6ef372u
      H3 = 0xa54ff53au
      H4 = 0x510e527fu
      H5 = 0x9b05688cu
      H6 = 0x1f83d9abu
      H7 = 0x5be0cd19u
      Buf = Array.zeroCreate<byte> 64
      BufLen = 0
      TotalBytes = 0L
      W = Array.zeroCreate<uint32> 64 }

let private sha256Compress (ctx: Sha256Ctx) (block: byte[]) (off: int) : unit =
    let w = ctx.W
    let mutable i = 0
    while i < 16 do
        let j = off + i * 4
        w.[i] <-
            (uint32 block.[j] <<< 24)
            ||| (uint32 block.[j + 1] <<< 16)
            ||| (uint32 block.[j + 2] <<< 8)
            ||| uint32 block.[j + 3]
        i <- i + 1
    while i < 64 do
        let wm15 = w.[i - 15]
        let s0 = (rotr32 wm15 7) ^^^ (rotr32 wm15 18) ^^^ (wm15 >>> 3)
        let wm2 = w.[i - 2]
        let s1 = (rotr32 wm2 17) ^^^ (rotr32 wm2 19) ^^^ (wm2 >>> 10)
        w.[i] <- w.[i - 16] + s0 + w.[i - 7] + s1
        i <- i + 1

    let mutable a = ctx.H0
    let mutable b = ctx.H1
    let mutable c = ctx.H2
    let mutable d = ctx.H3
    let mutable e = ctx.H4
    let mutable f = ctx.H5
    let mutable g = ctx.H6
    let mutable h = ctx.H7

    let mutable r = 0
    while r < 64 do
        let bigS1 = (rotr32 e 6) ^^^ (rotr32 e 11) ^^^ (rotr32 e 25)
        let ch = (e &&& f) ^^^ ((~~~e) &&& g)
        let temp1 = h + bigS1 + ch + sha256K.[r] + w.[r]
        let bigS0 = (rotr32 a 2) ^^^ (rotr32 a 13) ^^^ (rotr32 a 22)
        let maj = (a &&& b) ^^^ (a &&& c) ^^^ (b &&& c)
        let temp2 = bigS0 + maj
        h <- g
        g <- f
        f <- e
        e <- d + temp1
        d <- c
        c <- b
        b <- a
        a <- temp1 + temp2
        r <- r + 1

    ctx.H0 <- ctx.H0 + a
    ctx.H1 <- ctx.H1 + b
    ctx.H2 <- ctx.H2 + c
    ctx.H3 <- ctx.H3 + d
    ctx.H4 <- ctx.H4 + e
    ctx.H5 <- ctx.H5 + f
    ctx.H6 <- ctx.H6 + g
    ctx.H7 <- ctx.H7 + h

let private sha256Update (ctx: Sha256Ctx) (data: byte[]) (off: int) (len: int) : unit =
    let mutable pos = off
    let mutable remLen = len
    ctx.TotalBytes <- ctx.TotalBytes + int64 len
    if ctx.BufLen > 0 then
        let need = 64 - ctx.BufLen
        let take = if remLen < need then remLen else need
        copyBytes data pos ctx.Buf ctx.BufLen take
        ctx.BufLen <- ctx.BufLen + take
        pos <- pos + take
        remLen <- remLen - take
        if ctx.BufLen = 64 then
            sha256Compress ctx ctx.Buf 0
            ctx.BufLen <- 0
    while remLen >= 64 do
        sha256Compress ctx data pos
        pos <- pos + 64
        remLen <- remLen - 64
    if remLen > 0 then
        copyBytes data pos ctx.Buf 0 remLen
        ctx.BufLen <- remLen

let private writeU32BE (dst: byte[]) (off: int) (v: uint32) : unit =
    dst.[off] <- byte ((v >>> 24) &&& 0xFFu)
    dst.[off + 1] <- byte ((v >>> 16) &&& 0xFFu)
    dst.[off + 2] <- byte ((v >>> 8) &&& 0xFFu)
    dst.[off + 3] <- byte (v &&& 0xFFu)

let private sha256FinalHex (ctx: Sha256Ctx) : string =
    let bitLen = ctx.TotalBytes * 8L
    ctx.Buf.[ctx.BufLen] <- 0x80uy
    ctx.BufLen <- ctx.BufLen + 1
    if ctx.BufLen > 56 then
        while ctx.BufLen < 64 do
            ctx.Buf.[ctx.BufLen] <- 0uy
            ctx.BufLen <- ctx.BufLen + 1
        sha256Compress ctx ctx.Buf 0
        ctx.BufLen <- 0
    while ctx.BufLen < 56 do
        ctx.Buf.[ctx.BufLen] <- 0uy
        ctx.BufLen <- ctx.BufLen + 1
    writeU32BE ctx.Buf 56 (uint32 ((bitLen >>> 32) &&& 0xFFFFFFFFL))
    writeU32BE ctx.Buf 60 (uint32 (bitLen &&& 0xFFFFFFFFL))
    sha256Compress ctx ctx.Buf 0

    let raw = Array.zeroCreate<byte> 32
    writeU32BE raw 0 ctx.H0
    writeU32BE raw 4 ctx.H1
    writeU32BE raw 8 ctx.H2
    writeU32BE raw 12 ctx.H3
    writeU32BE raw 16 ctx.H4
    writeU32BE raw 20 ctx.H5
    writeU32BE raw 24 ctx.H6
    writeU32BE raw 28 ctx.H7

    let mutable s = ""
    let mutable i = 0
    while i < 32 do
        let b = int raw.[i]
        s <- s + string (hexDigit ((b >>> 4) &&& 0xF)) + string (hexDigit (b &&& 0xF))
        i <- i + 1
    s

/// Compute lowercase FIPS 180-4 SHA-256 hex digest of a byte array.
let sha256Hex (data: byte[]) : string =
    let ctx = sha256Init ()
    if not (isNull data) && data.Length > 0 then
        sha256Update ctx data 0 data.Length
    sha256FinalHex ctx

let private normalizeContentType (contentType: string) : string =
    if isNull contentType || contentType = "" then "application/octet-stream"
    else contentType

let private isValidDigestHex (hex: string) : bool =
    if isNull hex || hex.Length <> 64 then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < 64 do
            let c = int hex.[i]
            let isHex = (c >= 48 && c <= 57) || (c >= 97 && c <= 102)
            if not isHex then ok <- false
            i <- i + 1
        ok

// ============================================================================
// Liveness & core operations
// ============================================================================

let private isChainLive (blob: Blob) : bool =
    let mutable live = true
    let mutable cur = Some blob
    let mutable doneWalk = false
    while not doneWalk do
        match cur with
        | None -> doneWalk <- true
        | Some b ->
            if b.Revoked then
                live <- false
                doneWalk <- true
            else
                cur <- b.Parent
    live

/// Revoke this Blob capability and all sliced views derived from it.
let revoke (blob: Blob) : unit =
    blob.Revoked <- true

/// Return true if this Blob or any ancestor slice has been revoked.
let isRevoked (blob: Blob) : bool =
    not (isChainLive blob)

/// Return metadata for a Blob without reading payload bytes into RAM.
let stat (blob: Blob) : BlobResult<BlobStat> =
    if not (isChainLive blob) then Err Revoked
    else
        match blob.StatFn () with
        | Err e -> Err e
        | Ok s ->
            let digestHex =
                if s.DigestHex <> "" then s.DigestHex
                else
                    match blob.CachedDigest with
                    | Some d -> d
                    | None -> ""
            Ok { Size = s.Size
                 DigestHex = digestHex
                 ContentType = normalizeContentType s.ContentType
                 ReadOnly = true }

/// Return the byte length of a Blob without reading payload bytes into RAM.
let size (blob: Blob) : BlobResult<int64> =
    match stat blob with
    | Ok s -> Ok s.Size
    | Err e -> Err e

/// Read up to `len` bytes starting at `offset` without pinning the entire blob.
/// Returns an empty byte array at exact EOF (`offset = size`) or when `len = 0`.
/// Rejects negative offset/len or `offset > size` with Err OutOfRange.
let read (blob: Blob) (offset: int64) (len: int) : BlobResult<byte[]> =
    if not (isChainLive blob) then Err Revoked
    elif offset < 0L || len < 0 then Err InvalidArg
    else
        match blob.StatFn () with
        | Err e -> Err e
        | Ok s ->
            let total = s.Size
            if total < 0L then Err Corrupt
            elif offset > total then Err OutOfRange
            elif len = 0 || offset = total then Ok [||]
            else
                let remaining = total - offset
                let take = if int64 len < remaining then len else int remaining
                match blob.ReadAtFn offset take with
                | Err e -> Err e
                | Ok bytes ->
                    if isNull bytes || bytes.Length <> take then Err Corrupt
                    else Ok bytes

/// Compute (or return cached/provider-supplied) SHA-256 digest of a Blob.
/// Streams in `DefaultChunkBytes` (4 KiB) chunks so the whole blob is never
/// pinned in RAM.
let digest (blob: Blob) : BlobResult<BlobDigest> =
    if not (isChainLive blob) then Err Revoked
    else
        match blob.DigestFn with
        | Some fn ->
            match fn () with
            | Ok d -> Ok d
            | Err e -> Err e
        | None ->
            match blob.CachedDigest with
            | Some hex -> Ok { Algorithm = DigestAlgorithmSha256; Hex = hex }
            | None ->
                match blob.StatFn () with
                | Err e -> Err e
                | Ok s ->
                    let total = s.Size
                    if total < 0L then Err Corrupt
                    else
                        let ctx = sha256Init ()
                        let mutable pos = 0L
                        let mutable err : BlobError option = None
                        while pos < total && err.IsNone do
                            let remBytes = total - pos
                            let chunkLen = if int64 DefaultChunkBytes < remBytes then DefaultChunkBytes else int remBytes
                            match blob.ReadAtFn pos chunkLen with
                            | Err e -> err <- Some e
                            | Ok chunk ->
                                if isNull chunk || chunk.Length <> chunkLen then
                                    err <- Some Corrupt
                                else
                                    if chunkLen > 0 then
                                        sha256Update ctx chunk 0 chunkLen
                                    pos <- pos + int64 chunkLen
                        match err with
                        | Some e -> Err e
                        | None ->
                            Ok { Algorithm = DigestAlgorithmSha256; Hex = sha256FinalHex ctx }

/// Create a lazy, read-only sub-range view over `[offset, offset + len)`.
/// Performs zero payload reads when constructed and inherits parent revocation.
let slice (blob: Blob) (offset: int64) (len: int64) : BlobResult<Blob> =
    if not (isChainLive blob) then Err Revoked
    elif offset < 0L || len < 0L then Err InvalidArg
    else
        match blob.StatFn () with
        | Err e -> Err e
        | Ok s ->
            let total = s.Size
            if total < 0L then Err Corrupt
            elif offset > total || len > total - offset then Err OutOfRange
            else
                let isFullView = (offset = 0L && len = total)
                let cachedDigest = if isFullView then blob.CachedDigest else None
                let digestHook = if isFullView then blob.DigestFn else None
                let ct = normalizeContentType s.ContentType
                let statFn () =
                    if not (isChainLive blob) then Err Revoked
                    else
                        match blob.StatFn () with
                        | Err e -> Err e
                        | Ok ps ->
                            if ps.Size < offset + len then Err OutOfRange
                            else
                                let dh = if isFullView then ps.DigestHex else ""
                                Ok { Size = len; DigestHex = dh; ContentType = ct; ReadOnly = true }
                let readAt (relOff: int64) (take: int) =
                    if not (isChainLive blob) then Err Revoked
                    elif relOff < 0L || take < 0 then Err InvalidArg
                    elif relOff > len || int64 take > len - relOff then Err OutOfRange
                    elif take = 0 then Ok [||]
                    else blob.ReadAtFn (offset + relOff) take
                Ok {
                    TotalSize = len
                    ContentType = ct
                    CachedDigest = cachedDigest
                    ReadAtFn = readAt
                    StatFn = statFn
                    DigestFn = digestHook
                    Revoked = false
                    Parent = Some blob
                }

/// Read up to `maxBytes` into a contiguous byte array via chunked `read` calls.
let readAll (blob: Blob) (maxBytes: int) : BlobResult<byte[]> =
    if maxBytes < 0 then Err InvalidArg
    else
        match size blob with
        | Err e -> Err e
        | Ok total ->
            if total > int64 maxBytes then Err OutOfRange
            elif total = 0L then Ok [||]
            else
                let out = Array.zeroCreate<byte> (int total)
                let mutable pos = 0L
                let mutable err : BlobError option = None
                while pos < total && err.IsNone do
                    let remBytes = total - pos
                    let chunkLen = if int64 DefaultChunkBytes < remBytes then DefaultChunkBytes else int remBytes
                    match read blob pos chunkLen with
                    | Err e -> err <- Some e
                    | Ok chunk ->
                        if chunk.Length <> chunkLen then err <- Some Corrupt
                        else
                            if chunkLen > 0 then
                                copyBytes chunk 0 out (int pos) chunkLen
                            pos <- pos + int64 chunkLen
                match err with
                | Some e -> Err e
                | None -> Ok out

/// Read up to `len` bytes starting at `offset` into `dst.[dstOff..]`.
/// Returns the actual number of bytes copied (0 at EOF).
let readInto (blob: Blob) (offset: int64) (dst: byte[]) (dstOff: int) (len: int) : BlobResult<int> =
    if isNull dst || dstOff < 0 || len < 0 || dstOff > dst.Length - len then Err InvalidArg
    else
        match size blob with
        | Err e -> Err e
        | Ok total ->
            if offset < 0L then Err InvalidArg
            elif offset > total then Err OutOfRange
            elif len = 0 || offset = total then Ok 0
            else
                let remTotal = total - offset
                let want = if int64 len < remTotal then len else int remTotal
                let mutable copied = 0
                let mutable err : BlobError option = None
                while copied < want && err.IsNone do
                    let remWant = want - copied
                    let chunkLen = if DefaultChunkBytes < remWant then DefaultChunkBytes else remWant
                    match read blob (offset + int64 copied) chunkLen with
                    | Err e -> err <- Some e
                    | Ok chunk ->
                        if chunk.Length <> chunkLen then err <- Some Corrupt
                        else
                            if chunkLen > 0 then
                                copyBytes chunk 0 dst (dstOff + copied) chunkLen
                            copied <- copied + chunkLen
                match err with
                | Some e -> Err e
                | None -> Ok copied

// ============================================================================
// Constructors & adapters (on-demand + RAM-backed)
// ============================================================================

/// Construct a Blob from explicit hooks without forcing payload bytes into RAM.
let createWithHooks
    (totalSize: int64)
    (contentType: string)
    (statHook: unit -> BlobResult<BlobStat>)
    (digestHook: (unit -> BlobResult<BlobDigest>) option)
    (readAt: int64 -> int -> BlobResult<byte[]>)
    : BlobResult<Blob> =
    if totalSize < 0L then Err InvalidArg
    else
        let ct = normalizeContentType contentType
        Ok {
            TotalSize = totalSize
            ContentType = ct
            CachedDigest = None
            ReadAtFn = readAt
            StatFn = statHook
            DigestFn = digestHook
            Revoked = false
            Parent = None
        }

/// Construct a non-RAM-pinned Blob backed by an on-demand range reader.
let create (totalSize: int64) (contentType: string) (readAt: int64 -> int -> BlobResult<byte[]>) : BlobResult<Blob> =
    if totalSize < 0L then Err InvalidArg
    else
        let ct = normalizeContentType contentType
        let statFn () = Ok { Size = totalSize; DigestHex = ""; ContentType = ct; ReadOnly = true }
        createWithHooks totalSize ct statFn None readAt

/// Construct a non-RAM-pinned Blob with an authoritative precomputed SHA-256 hex digest.
let createWithDigest
    (totalSize: int64)
    (contentType: string)
    (digestHex: string)
    (readAt: int64 -> int -> BlobResult<byte[]>)
    : BlobResult<Blob> =
    if totalSize < 0L || not (isValidDigestHex digestHex) then Err InvalidArg
    else
        let ct = normalizeContentType contentType
        let statFn () = Ok { Size = totalSize; DigestHex = digestHex; ContentType = ct; ReadOnly = true }
        Ok {
            TotalSize = totalSize
            ContentType = ct
            CachedDigest = Some digestHex
            ReadAtFn = readAt
            StatFn = statFn
            DigestFn = None
            Revoked = false
            Parent = None
        }

/// Construct a non-RAM-pinned Blob over a fixed-size page/block reader.
/// Only pages overlapping `[offset, offset + len)` are requested on each read.
let ofPagedReader
    (totalSize: int64)
    (pageSize: int)
    (contentType: string)
    (readPage: int64 -> BlobResult<byte[]>)
    : BlobResult<Blob> =
    if totalSize < 0L || pageSize <= 0 then Err InvalidArg
    else
        let ps64 = int64 pageSize
        let readAt (offset: int64) (len: int) =
            let out = Array.zeroCreate<byte> len
            let mutable copied = 0
            let mutable err : BlobError option = None
            while copied < len && err.IsNone do
                let curPos = offset + int64 copied
                let pageIdx = curPos / ps64
                let pageOff = int (curPos % ps64)
                let availInPage = pageSize - pageOff
                let take = if len - copied < availInPage then len - copied else availInPage
                match readPage pageIdx with
                | Err e -> err <- Some e
                | Ok pageData ->
                    if isNull pageData || pageData.Length < pageOff + take then
                        err <- Some Corrupt
                    else
                        copyBytes pageData pageOff out copied take
                        copied <- copied + take
            match err with
            | Some e -> Err e
            | None -> Ok out
        create totalSize contentType readAt

/// Empty 0-byte read-only Blob adapter.
let empty (contentType: string) : Blob =
    let ct = normalizeContentType contentType
    let statFn () = Ok { Size = 0L; DigestHex = ""; ContentType = ct; ReadOnly = true }
    let readAt _ _ = Ok [||]
    { TotalSize = 0L
      ContentType = ct
      CachedDigest = None
      ReadAtFn = readAt
      StatFn = statFn
      DigestFn = None
      Revoked = false
      Parent = None }

/// RAM-backed immutable Blob adapter over a defensive copy of `data`.
let ofBytes (data: byte[]) (contentType: string) : Blob =
    if isNull data || data.Length = 0 then empty contentType
    else
        let snapshot = cloneRange data 0 data.Length
        let len64 = int64 snapshot.Length
        let ct = normalizeContentType contentType
        let statFn () = Ok { Size = len64; DigestHex = ""; ContentType = ct; ReadOnly = true }
        let readAt (offset: int64) (len: int) = Ok (cloneRange snapshot (int offset) len)
        { TotalSize = len64
          ContentType = ct
          CachedDigest = None
          ReadAtFn = readAt
          StatFn = statFn
          DigestFn = None
          Revoked = false
          Parent = None }

/// RAM-backed immutable Blob adapter over a defensive copy of `data.[offset .. offset + len - 1]`.
let ofRange (data: byte[]) (offset: int) (len: int) (contentType: string) : BlobResult<Blob> =
    if isNull data || offset < 0 || len < 0 || offset > data.Length - len then Err OutOfRange
    else
        let snapshot = cloneRange data offset len
        Ok (ofBytes snapshot contentType)

#if RBT
// ============================================================================
// Kernel adapters: zero-copy FrozenBuf views, KPtr chunked copy, CapRpc Blob/1
// ============================================================================

open Units
open Base
open Page
open Ipc

let private freezeChunk (data: byte[]) : FrozenBuf =
    let len = data.Length
    let h = bufAllocPrivate (max 1 len * 1<bytes>)
    if h = 0 then noFrozenBuf
    else
        let mutable off = 0
        while off < len do
            let n = min (len - off) (bufSpan h off)
            let p = bufAtPtr h off n
            for i = 0 to n - 1 do
                kWr8 p (i * 1<bytes>) (int data.[off + i])
            off <- off + n
        bufSetLen h len
        let frozen = bufFreeze h
        if frozen = noFrozenBuf then bufRelease h
        frozen

let private int64ToDec (v: int64) : string =
    if v = 0L then "0"
    else
        let mutable n = if v < 0L then -v else v
        let buf = Array.zeroCreate<byte> 24
        let mutable i = 24
        while n > 0L && i > 0 do
            i <- i - 1
            buf.[i] <- byte (48L + (n % 10L))
            n <- n / 10L
        if v < 0L && i > 0 then
            i <- i - 1
            buf.[i] <- 45uy
        let len = 24 - i
        let tmp = pageAllocK ()
        if kIsNull tmp then ""
        else
            for j = 0 to len - 1 do
                kWr8 tmp (j * 1<bytes>) (int buf.[i + j])
            let s = strFromBytes tmp (len * 1<bytes>)
            pageFreeK tmp
            s

let private parseOffsetLen (s: string) : (int64 * int64) option =
    if isNull s || s.Length = 0 then None
    else
        let mutable colon = -1
        let mutable i = 0
        while i < s.Length && colon < 0 do
            if s.[i] = ':' then colon <- i
            i <- i + 1
        if colon <= 0 || colon >= s.Length - 1 then None
        else
            let parsePart startIdx endIdx =
                let mutable v = 0L
                let mutable ok = endIdx > startIdx
                let mutable k = startIdx
                while ok && k < endIdx do
                    let c = int s.[k]
                    if c < 48 || c > 57 then ok <- false
                    else
                        let d = int64 (c - 48)
                        if v > (0x7FFFFFFFFFFFFFFFL - d) / 10L then ok <- false
                        else v <- v * 10L + d
                    k <- k + 1
                if ok then Some v else None
            match parsePart 0 colon, parsePart (colon + 1) s.Length with
            | Some off, Some len -> Some (off, len)
            | _ -> None

let private mapErrToCapRpc (e: BlobError) : int =
    match e with
    | Revoked | Denied -> CapRpc.denied
    | InvalidArg | OutOfRange -> CapRpc.badType
    | NotFound -> CapRpc.unknown
    | BackendError | Corrupt -> CapRpc.closed

/// Zero-copy on-demand Blob view over a sub-range `[offset, offset + len)` of a FrozenBuf.
/// Never duplicates the full FrozenBuf into a managed byte[].
let ofFrozenRange (buf: FrozenBuf) (offset: int<bytes>) (len: int<bytes>) (contentType: string) : BlobResult<Blob> =
    if buf = noFrozenBuf then Err InvalidArg
    else
        let total = bufFrozenLength buf
        let off = int offset
        let n = int len
        if off < 0 || n < 0 || off > total || n > total - off then Err OutOfRange
        else
            let ct = normalizeContentType contentType
            let statFn () = Ok { Size = int64 n; DigestHex = ""; ContentType = ct; ReadOnly = true }
            let readAt (relOff: int64) (take: int) =
                let out = Array.zeroCreate<byte> take
                if take > 0 then
                    let srcOff = off + int relOff
                    let tmp = bufAllocPrivate (take * 1<bytes>)
                    if tmp <> 0 && bufIsContig tmp = 1 then
                        let p = bufAddrPtr tmp
                        bufFrozenCopyOut buf (srcOff * 1<bytes>) p (take * 1<bytes>) |> ignore
                        for i = 0 to take - 1 do
                            out.[i] <- byte (kRd8 p (i * 1<bytes>))
                        bufRelease tmp
                    else
                        if tmp <> 0 then bufRelease tmp
                        for i = 0 to take - 1 do
                            out.[i] <- byte (bufFrozenRd8 buf ((srcOff + i) * 1<bytes>))
                Ok out
            createWithHooks (int64 n) ct statFn None readAt

/// Zero-copy on-demand Blob view over an entire FrozenBuf.
let ofFrozenBuf (buf: FrozenBuf) (contentType: string) : BlobResult<Blob> =
    if buf = noFrozenBuf then Err InvalidArg
    else ofFrozenRange buf 0<bytes> (bufFrozenLength buf * 1<bytes>) contentType

/// Stream up to `len` bytes from `blob` starting at `offset` directly into `dst`.
let readIntoKPtr (blob: Blob) (offset: int64) (dst: KPtr) (len: int<bytes>) : BlobResult<int<bytes>> =
    if kIsNull dst || len < 0<bytes> then Err InvalidArg
    elif len = 0<bytes> then Ok 0<bytes>
    else
        match size blob with
        | Err e -> Err e
        | Ok total ->
            if offset < 0L then Err InvalidArg
            elif offset > total then Err OutOfRange
            else
                let want = min (int64 (int len)) (total - offset) |> int
                let mutable copied = 0
                let mutable err : BlobError option = None
                while copied < want && err.IsNone do
                    let chunkLen = min DefaultChunkBytes (want - copied)
                    match read blob (offset + int64 copied) chunkLen with
                    | Err e -> err <- Some e
                    | Ok chunk ->
                        if chunk.Length <> chunkLen then err <- Some Corrupt
                        else
                            for i = 0 to chunkLen - 1 do
                                kWr8 dst ((copied + i) * 1<bytes>) (int chunk.[i])
                            copied <- copied + chunkLen
                match err with
                | Some e -> Err e
                | None -> Ok (copied * 1<bytes>)

/// Expose a Blob as a read-only "Blob/1" CapRpc service.
/// Methods:
///   2 "size"   (Empty -> Word): byte length
///   3 "stat"   (Empty -> Text): "size|digestHex|contentType|1" (never hashes payload)
///   4 "digest" (Empty -> Text): "sha256:<64-hex>" (streams in 4 KiB chunks)
///   5 "read"   (Text  -> Bytes): arg "offset:len" (len <= MaxRpcReadBytes=65536)
///   6 "slice"  (Text  -> Object): arg "offset:len" -> child "Blob/1" capability
let rec capRpcService (blob: Blob) : CapRpc.Value =
    CapRpc.service "Blob/1" [|
        CapRpc.methodOf 2 "size" CapRpc.emptyKind CapRpc.wordKind (fun _ ->
            match size blob with
            | Ok sz -> CapRpc.Word sz
            | Err e -> CapRpc.Error (mapErrToCapRpc e))
        CapRpc.methodOf 3 "stat" CapRpc.emptyKind CapRpc.textKind (fun _ ->
            match stat blob with
            | Ok s ->
                let ro = if s.ReadOnly then "1" else "0"
                CapRpc.Text (int64ToDec s.Size + "|" + s.DigestHex + "|" + s.ContentType + "|" + ro)
            | Err e -> CapRpc.Error (mapErrToCapRpc e))
        CapRpc.methodOf 4 "digest" CapRpc.emptyKind CapRpc.textKind (fun _ ->
            match digest blob with
            | Ok d -> CapRpc.Text (d.Algorithm + ":" + d.Hex)
            | Err e -> CapRpc.Error (mapErrToCapRpc e))
        CapRpc.methodOf 5 "read" CapRpc.textKind CapRpc.bytesKind (fun arg ->
            match arg with
            | CapRpc.Text spec ->
                match parseOffsetLen spec with
                | None -> CapRpc.Error CapRpc.badType
                | Some (off, len64) ->
                    if len64 < 0L || len64 > int64 MaxRpcReadBytes then
                        CapRpc.Error CapRpc.badType
                    else
                        match read blob off (int len64) with
                        | Ok bytes ->
                            let frozen = freezeChunk bytes
                            if frozen = noFrozenBuf then CapRpc.Error CapRpc.exhausted
                            else CapRpc.Bytes frozen
                        | Err e -> CapRpc.Error (mapErrToCapRpc e)
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 6 "slice" CapRpc.textKind CapRpc.objectKind (fun arg ->
            match arg with
            | CapRpc.Text spec ->
                match parseOffsetLen spec with
                | None -> CapRpc.Error CapRpc.badType
                | Some (off, len64) ->
                    match slice blob off len64 with
                    | Ok sub -> capRpcService sub
                    | Err e -> CapRpc.Error (mapErrToCapRpc e)
            | _ -> CapRpc.Error CapRpc.badType)
    |]
#endif
