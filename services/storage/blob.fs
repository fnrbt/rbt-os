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
// Portable core (identical on host FSI and rbtc --kernel --define ADDR64
// --define RBT), except that SHA-256 comes from lib/crypto/sha256_stream.fs on
// RBT and from .NET on the host. Kernel FrozenBuf / KPtr / CapRpc helpers are
// gated under #if RBT.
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
// Pure byte helpers & SHA-256 (RBT: Sha256Stream; host: .NET)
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

#if RBT
let private hashUpdate (hash: Sha256Stream.Context) (data: byte[]) (count: int) : unit =
    Sha256Stream.update hash data 0 count

/// Lowercase hex digest of everything `feed` absorbs, or the error it returns.
let private hashWith (feed: Sha256Stream.Context -> BlobResult<unit>) : BlobResult<string> =
    Sha256Stream.withHash (Err BackendError) (fun hash ->
        match feed hash with
        | Err e -> Err e
        | Ok () ->
            match Sha256Stream.finishHex hash with
            | Some hex -> Ok hex
            | None -> Err BackendError)

/// Compute lowercase FIPS 180-4 SHA-256 hex digest of a byte array (null = empty).
let sha256Hex (data: byte[]) : string =
    Sha256Stream.hashHex (if isNull data then [||] else data)
#else
let private hashUpdate (hash: System.Security.Cryptography.IncrementalHash) (data: byte[]) (count: int) : unit =
    hash.AppendData(data, 0, count)

/// Lowercase hex digest of everything `feed` absorbs, or the error it returns.
let private hashWith (feed: System.Security.Cryptography.IncrementalHash -> BlobResult<unit>) : BlobResult<string> =
    use hash =
        System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256)
    match feed hash with
    | Err e -> Err e
    | Ok () -> Ok (System.Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant())

/// Compute lowercase FIPS 180-4 SHA-256 hex digest of a byte array (null = empty).
let sha256Hex (data: byte[]) : string =
    let bytes : byte[] = if isNull data then [||] else data
    System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant()
#endif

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
                        let hashed =
                            hashWith (fun hash ->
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
                                            hashUpdate hash chunk chunkLen
                                            pos <- pos + int64 chunkLen
                                match err with
                                | Some e -> Err e
                                | None -> Ok ())
                        match hashed with
                        | Err e -> Err e
                        | Ok hex -> Ok { Algorithm = DigestAlgorithmSha256; Hex = hex }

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
