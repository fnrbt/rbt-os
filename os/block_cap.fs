module BlockCap

// ============================================================================
// Block/1: generic capability-scoped block device service (os/block_cap.fs).
//
// Completely decoupled from GPT partitions and raw bdev handles.
// Adapters are provided for:
//   - in-memory byte arrays (`ofMemory` / `createMemory`)
//   - `BlockLease.SessionGrant` sub-ranges (`ofLease`)
//   - `BlockPool.Catalog` named volumes (`ofPoolVolume`)
//
// Security invariants:
//   - Every BlockCap carries attenuated rights (Read, Write, Flush).
//   - `revoke` invalidates the shared BlockCore across all derived views.
//   - Zero-copy `read_shm` / `write_shm` enforce per-owner Shm/1 handle
//     isolation, bounds checks without integer overflow, and reject read-only
//     or permanently sealed Shm/1 regions as read destinations (while permitting
//     RO/sealed Shm/1 as immutable write sources).
//
// Pure F# subset compatible with rbt-compiler; compiles under dotnet fsi with
// -d:HOST_TEST for host unit verification.
// ============================================================================

#if !HOST_TEST
open Units
open Addr
#endif

[<Literal>]
let DefaultBlockSize = 4096

[<Literal>]
let MaxRpcBlocks = 256

[<Literal>]
let WriteHeaderBytes = 12

// Rights bitmask values.
[<Literal>]
let RightRead = 1

[<Literal>]
let RightWrite = 2

[<Literal>]
let RightFlush = 4

[<Literal>]
let RightMaskAll = 7

// Error codes matching CapRpc (os/cap_rpc.fs).
[<Literal>]
let private rpcClosed = 1
[<Literal>]
let private rpcUnknown = 2
[<Literal>]
let private rpcBadType = 3
[<Literal>]
let private rpcDenied = 5

type BlockError =
    | Revoked
    | Denied
    | ReadOnly
    | OutOfBounds
    | InvalidArg
    | IoError
    | ShmError of Shm.ShmError

type BlockResult<'T> =
    | Ok of 'T
    | Err of BlockError

type BlockRights = {
    CanRead: bool
    CanWrite: bool
    CanFlush: bool
}

let fullRights : BlockRights =
    { CanRead = true; CanWrite = true; CanFlush = true }

let readOnlyRights : BlockRights =
    { CanRead = true; CanWrite = false; CanFlush = false }

let rightsToMask (r: BlockRights) : int =
    let mutable m = 0
    if r.CanRead then m <- m ||| RightRead
    if r.CanWrite then m <- m ||| RightWrite
    if r.CanFlush then m <- m ||| RightFlush
    m

let rightsOfMask (mask: int) : BlockResult<BlockRights> =
    if (mask &&& ~~~RightMaskAll) <> 0 then
        Err InvalidArg
    else
        Ok {
            CanRead = (mask &&& RightRead) <> 0
            CanWrite = (mask &&& RightWrite) <> 0
            CanFlush = (mask &&& RightFlush) <> 0
        }

type BlockBackend = {
    BlockSize: int
    TotalBlocks: int64
    ReadBlock: int64 -> byte[] -> int -> bool
    WriteBlock: int64 -> byte[] -> int -> bool
    Flush: unit -> bool
}

type BlockCore = {
    Backend: BlockBackend
    StartBlock: int64
    BlockCount: int64
    mutable Revoked: bool
}

type BlockCap = {
    Core: BlockCore
    Rights: BlockRights
    mutable Closed: bool
}

let mapErrToCapRpc (e: BlockError) : int =
    match e with
    | Revoked | Denied | ReadOnly -> rpcDenied
    | InvalidArg | OutOfBounds -> rpcBadType
    | IoError -> rpcClosed
    | ShmError se -> Shm.mapErrToCapRpc se

// ============================================================================
// Pure little-endian & decimal parsing helpers (clean in FSI and rbtc)
// ============================================================================

let private readU32LE (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let private readI64LE (buf: byte[]) (off: int) : int64 =
    let lo = int64 (readU32LE buf off)
    let hi = int64 (readU32LE buf (off + 4))
    lo ||| (hi <<< 32)

let private int64ToDec (v: int64) : string =
    if v = 0L then "0"
    else
        let digits = "0123456789"
        let neg = v < 0L
        let mutable n = if neg then -v else v
        let buf = Array.zeroCreate<char> 24
        let mutable pos = 0
        while n > 0L do
            let d = int (n % 10L)
            buf.[pos] <- digits.[d]
            pos <- pos + 1
            n <- n / 10L
        let mutable out = if neg then "-" else ""
        let mutable i = pos - 1
        while i >= 0 do
            out <- out + string buf.[i]
            i <- i - 1
        out

let private parseDecI64 (s: string) (startIdx: int) (endIdx: int) : int64 option =
    if startIdx >= endIdx || startIdx < 0 || endIdx > s.Length then
        None
    else
        let mutable acc = 0L
        let mutable ok = true
        let mutable i = startIdx
        while i < endIdx && ok do
            let c = int s.[i]
            if c < 48 || c > 57 then
                ok <- false
            else
                let d = int64 (c - 48)
                if acc > (0x7FFFFFFFFFFFFFFFL - d) / 10L then
                    ok <- false
                else
                    acc <- acc * 10L + d
            i <- i + 1
        if ok then Some acc else None

let private parseColon2 (s: string) : (int64 * int64) option =
    if isNull s then None
    else
        let mutable sep = -1
        let mutable i = 0
        while i < s.Length do
            if s.[i] = ':' then
                if sep < 0 then sep <- i else sep <- -2
            i <- i + 1
        if sep <= 0 then None
        else
            match parseDecI64 s 0 sep, parseDecI64 s (sep + 1) s.Length with
            | Some a, Some b -> Some (a, b)
            | _ -> None

let private parseColon4 (s: string) : (int64 * int64 * int64 * int64) option =
    if isNull s then None
    else
        let mutable seps = [| -1; -1; -1 |]
        let mutable cnt = 0
        let mutable bad = false
        let mutable i = 0
        while i < s.Length && not bad do
            if s.[i] = ':' then
                if cnt >= 3 then bad <- true
                else
                    seps.[cnt] <- i
                    cnt <- cnt + 1
            i <- i + 1
        if bad || cnt <> 3 then None
        else
            match parseDecI64 s 0 seps.[0],
                  parseDecI64 s (seps.[0] + 1) seps.[1],
                  parseDecI64 s (seps.[1] + 1) seps.[2],
                  parseDecI64 s (seps.[2] + 1) s.Length with
            | Some a, Some b, Some c, Some d -> Some (a, b, c, d)
            | _ -> None

// ============================================================================
// Core Block/1 capability API
// ============================================================================

let isLive (cap: BlockCap) : bool =
    not cap.Closed && not cap.Core.Revoked

let createSlice (backend: BlockBackend) (startBlock: int64) (blockCount: int64) (rights: BlockRights) : BlockResult<BlockCap> =
    if backend.BlockSize <= 0 || backend.TotalBlocks < 0L then
        Err InvalidArg
    elif startBlock < 0L || blockCount < 0L || startBlock > backend.TotalBlocks || blockCount > backend.TotalBlocks - startBlock then
        Err OutOfBounds
    else
        Ok {
            Core = {
                Backend = backend
                StartBlock = startBlock
                BlockCount = blockCount
                Revoked = false
            }
            Rights = rights
            Closed = false
        }

let create (backend: BlockBackend) (rights: BlockRights) : BlockResult<BlockCap> =
    createSlice backend 0L backend.TotalBlocks rights

let blockSize (cap: BlockCap) : int =
    cap.Core.Backend.BlockSize

let blockCount (cap: BlockCap) : BlockResult<int64> =
    if not (isLive cap) then Err Revoked
    else Ok cap.Core.BlockCount

/// Return struct (totalBlocks, blockSize, rightsMask).
let info (cap: BlockCap) : BlockResult<struct (int64 * int * int)> =
    if not (isLive cap) then Err Revoked
    else Ok (struct (cap.Core.BlockCount, cap.Core.Backend.BlockSize, rightsToMask cap.Rights))

/// Derive a capability with attenuated rights (cannot escalate any bit).
let attenuate (cap: BlockCap) (requested: BlockRights) : BlockResult<BlockCap> =
    if not (isLive cap) then Err Revoked
    else
        Ok {
            Core = cap.Core
            Rights = {
                CanRead = cap.Rights.CanRead && requested.CanRead
                CanWrite = cap.Rights.CanWrite && requested.CanWrite
                CanFlush = cap.Rights.CanFlush && requested.CanFlush
            }
            Closed = false
        }

/// Derive a permanently read-only view (drops Write and Flush rights).
let attenuateReadOnly (cap: BlockCap) : BlockResult<BlockCap> =
    attenuate cap readOnlyRights

/// Immediately revoke the backing core across ALL derived BlockCap views.
let revoke (cap: BlockCap) : unit =
    cap.Core.Revoked <- true

/// Close only this capability handle (leaves other views live).
let close (cap: BlockCap) : unit =
    cap.Closed <- true

let private checkBlockRange (cap: BlockCap) (lba: int64) (count: int) : BlockResult<unit> =
    if count < 0 || lba < 0L || lba > cap.Core.BlockCount || int64 count > cap.Core.BlockCount - lba then
        Err OutOfBounds
    else
        Ok ()

let readBlocks (cap: BlockCap) (lba: int64) (count: int) (dst: byte[]) (dstOff: int) : BlockResult<unit> =
    if not (isLive cap) then Err Revoked
    elif not cap.Rights.CanRead then Err Denied
    else
        match checkBlockRange cap lba count with
        | Err e -> Err e
        | Ok () ->
            let bs = cap.Core.Backend.BlockSize
            if dstOff < 0 || dstOff > dst.Length then Err InvalidArg
            elif int64 count > int64 (dst.Length - dstOff) / int64 bs then Err InvalidArg
            else
                let mutable i = 0
                let mutable ok = true
                while i < count && ok do
                    let phys = cap.Core.StartBlock + lba + int64 i
                    if not (cap.Core.Backend.ReadBlock phys dst (dstOff + i * bs)) then
                        ok <- false
                    i <- i + 1
                if ok then Ok () else Err IoError

let writeBlocks (cap: BlockCap) (lba: int64) (count: int) (src: byte[]) (srcOff: int) : BlockResult<unit> =
    if not (isLive cap) then Err Revoked
    elif not cap.Rights.CanWrite then Err ReadOnly
    else
        match checkBlockRange cap lba count with
        | Err e -> Err e
        | Ok () ->
            let bs = cap.Core.Backend.BlockSize
            if srcOff < 0 || srcOff > src.Length then Err InvalidArg
            elif int64 count > int64 (src.Length - srcOff) / int64 bs then Err InvalidArg
            else
                let mutable i = 0
                let mutable ok = true
                while i < count && ok do
                    let phys = cap.Core.StartBlock + lba + int64 i
                    if not (cap.Core.Backend.WriteBlock phys src (srcOff + i * bs)) then
                        ok <- false
                    i <- i + 1
                if ok then Ok () else Err IoError

let flush (cap: BlockCap) : BlockResult<unit> =
    if not (isLive cap) then Err Revoked
    elif not cap.Rights.CanFlush then Err Denied
    elif cap.Core.Backend.Flush () then Ok ()
    else Err IoError

// ============================================================================
// Zero-copy Shm/1 pool I/O
// ============================================================================

/// Read `count` blocks from `lba` directly into `shm` starting at byte offset `shmOff`.
/// Rejects revoked, read-only, and permanently sealed Shm/1 targets.
let readIntoShm (cap: BlockCap) (lba: int64) (count: int) (shm: Shm.ShmCap) (shmOff: int64) : BlockResult<unit> =
    if not (isLive cap) then Err Revoked
    elif not cap.Rights.CanRead then Err Denied
    elif not (Shm.isLive shm) then Err (ShmError Shm.Revoked)
    elif Shm.isSealed shm then Err (ShmError Shm.Sealed)
    elif not shm.Rights.CanWrite then Err (ShmError Shm.ReadOnly)
    else
        match checkBlockRange cap lba count with
        | Err e -> Err e
        | Ok () ->
            let bs = cap.Core.Backend.BlockSize
            let shmSz = Shm.sizeBytes shm
            if shmOff < 0L || shmOff > shmSz then Err (ShmError Shm.OutOfBounds)
            elif int64 count > (shmSz - shmOff) / int64 bs then Err (ShmError Shm.OutOfBounds)
            elif count = 0 then Ok ()
            else
                let blkBuf = Array.zeroCreate<byte> bs
                let mutable i = 0
                let mutable err : BlockError option = None
                while i < count && err.IsNone do
                    let phys = cap.Core.StartBlock + lba + int64 i
                    if not (cap.Core.Backend.ReadBlock phys blkBuf 0) then
                        err <- Some IoError
                    else
                        let dstOff = shmOff + int64 i * int64 bs
                        match Shm.writeBytes shm dstOff blkBuf 0 bs with
                        | Shm.Ok () -> ()
                        | Shm.Err se -> err <- Some (ShmError se)
                    i <- i + 1
                match err with
                | None -> Ok ()
                | Some e -> Err e

/// Write `count` blocks to `lba` from `shm` starting at byte offset `shmOff`.
/// Permits read-only and permanently sealed Shm/1 buffers as immutable sources.
let writeFromShm (cap: BlockCap) (lba: int64) (count: int) (shm: Shm.ShmCap) (shmOff: int64) : BlockResult<unit> =
    if not (isLive cap) then Err Revoked
    elif not cap.Rights.CanWrite then Err ReadOnly
    elif not (Shm.isLive shm) then Err (ShmError Shm.Revoked)
    elif not shm.Rights.CanRead then Err (ShmError Shm.Denied)
    else
        match checkBlockRange cap lba count with
        | Err e -> Err e
        | Ok () ->
            let bs = cap.Core.Backend.BlockSize
            let shmSz = Shm.sizeBytes shm
            if shmOff < 0L || shmOff > shmSz then Err (ShmError Shm.OutOfBounds)
            elif int64 count > (shmSz - shmOff) / int64 bs then Err (ShmError Shm.OutOfBounds)
            elif count = 0 then Ok ()
            else
                let blkBuf = Array.zeroCreate<byte> bs
                let mutable i = 0
                let mutable err : BlockError option = None
                while i < count && err.IsNone do
                    let srcOff = shmOff + int64 i * int64 bs
                    match Shm.readBytes shm srcOff blkBuf 0 bs with
                    | Shm.Err se -> err <- Some (ShmError se)
                    | Shm.Ok () ->
                        let phys = cap.Core.StartBlock + lba + int64 i
                        if not (cap.Core.Backend.WriteBlock phys blkBuf 0) then
                            err <- Some IoError
                    i <- i + 1
                match err with
                | None -> Ok ()
                | Some e -> Err e

let readShmByHandle (ownerId: int64) (cap: BlockCap) (lba: int64) (count: int) (shmHandle: int64) (shmOff: int64) : BlockResult<unit> =
    match Shm.lookupHandle ownerId shmHandle with
    | None -> Err (ShmError Shm.NotFound)
    | Some shm -> readIntoShm cap lba count shm shmOff

let writeShmByHandle (ownerId: int64) (cap: BlockCap) (lba: int64) (count: int) (shmHandle: int64) (shmOff: int64) : BlockResult<unit> =
    match Shm.lookupHandle ownerId shmHandle with
    | None -> Err (ShmError Shm.NotFound)
    | Some shm -> writeFromShm cap lba count shm shmOff

// ============================================================================
// Decoupled backend adapters (no GPT / partition dependency)
// ============================================================================

/// Adapt an in-memory byte array whose length is an exact multiple of `blockSize`.
let ofMemory (backing: byte[]) (blockSize: int) (rights: BlockRights) : BlockResult<BlockCap> =
    if isNull (box backing) || blockSize <= 0 || (backing.Length % blockSize) <> 0 then
        Err InvalidArg
    else
        let total = int64 (backing.Length / blockSize)
        let backend : BlockBackend = {
            BlockSize = blockSize
            TotalBlocks = total
            ReadBlock = fun blk dst dstOff ->
                if blk < 0L || blk >= total || dstOff < 0 || dstOff > dst.Length - blockSize then
                    false
                else
                    let srcOff = int blk * blockSize
                    let mutable i = 0
                    while i < blockSize do
                        dst.[dstOff + i] <- backing.[srcOff + i]
                        i <- i + 1
                    true
            WriteBlock = fun blk src srcOff ->
                if blk < 0L || blk >= total || srcOff < 0 || srcOff > src.Length - blockSize then
                    false
                else
                    let dstOff = int blk * blockSize
                    let mutable i = 0
                    while i < blockSize do
                        backing.[dstOff + i] <- src.[srcOff + i]
                        i <- i + 1
                    true
            Flush = fun () -> true
        }
        create backend rights

/// Allocate a zero-initialized in-memory block device capability.
let createMemory (blockCount: int) (blockSize: int) (rights: BlockRights) : BlockResult<BlockCap> =
    if blockCount < 0 || blockSize <= 0 then
        Err InvalidArg
    elif int64 blockCount * int64 blockSize > 0x7FFFFFFFL then
        Err InvalidArg
    else
        ofMemory (Array.zeroCreate<byte> (blockCount * blockSize)) blockSize rights

/// Adapt a sub-range `[startBlock, startBlock + blockCount)` of a BlockLease SessionGrant.
let ofLease (session: BlockLease.SessionGrant) (startBlock: int64) (blockCount: int64) (rights: BlockRights) : BlockResult<BlockCap> =
    match BlockLease.capacity session with
    | BlockLease.Err BlockLease.Revoked -> Err Revoked
    | BlockLease.Err _ -> Err IoError
    | BlockLease.Ok cap ->
        let total = int64 cap
        let backend : BlockBackend = {
            BlockSize = BlockLease.BlockSize
            TotalBlocks = total
            ReadBlock = fun blk dst dstOff ->
                if blk < 0L || blk > 0x7FFFFFFFL then false
                else
                    match BlockLease.readBlock session (int blk) dst dstOff with
                    | BlockLease.Ok () -> true
                    | BlockLease.Err _ -> false
            WriteBlock = fun blk src srcOff ->
                if blk < 0L || blk > 0x7FFFFFFFL then false
                else
                    match BlockLease.writeBlock session (int blk) src srcOff with
                    | BlockLease.Ok () -> true
                    | BlockLease.Err _ -> false
            Flush = fun () ->
                match BlockLease.flush session with
                | BlockLease.Ok () -> true
                | BlockLease.Err _ -> false
        }
        createSlice backend startBlock blockCount rights

/// Adapt a named volume from a BlockPool.Catalog.
/// When `writable = false`, Write and Flush rights are automatically stripped.
let ofPoolVolume (catalog: BlockPool.Catalog) (volumeName: string) (writable: bool) (rights: BlockRights) : BlockResult<BlockCap> =
    match BlockPool.openOwner catalog volumeName with
    | BlockPool.Err _ -> Err IoError
    | BlockPool.Ok owner ->
        match BlockLease.delegateSession owner writable with
        | BlockLease.Err _ -> Err IoError
        | BlockLease.Ok session ->
            match BlockLease.capacity session with
            | BlockLease.Err _ -> Err IoError
            | BlockLease.Ok cap ->
                let effRights =
                    if writable then rights
                    else { CanRead = rights.CanRead; CanWrite = false; CanFlush = false }
                ofLease session 0L (int64 cap) effRights

// ============================================================================
// CapRpc "Block/1" service
//   2 "info"         (Empty -> Text)   : "totalBlocks|blockSize|rightsMask"
//   3 "read"         (Text  -> Bytes)  : arg "lba:count"
//   4 "write"        (Bytes -> Word)   : [u64LE lba][u32LE count][payload...]
//   5 "flush"        (Empty -> Bool)   : flush backend
//   6 "read_shm"     (Text  -> Word)   : arg "lba:count:shmHandle:shmOff"
//   7 "write_shm"    (Text  -> Word)   : arg "lba:count:shmHandle:shmOff"
//   8 "attenuate_ro" (Empty -> Object) : derive a read-only "Block/1" cap
// ============================================================================

let private handleWritePayload (cap: BlockCap) (raw: byte[]) : BlockResult<int64> =
    if raw.Length < WriteHeaderBytes then
        Err InvalidArg
    else
        let lba = readI64LE raw 0
        let countU = readU32LE raw 8
        if countU > uint32 MaxRpcBlocks then
            Err InvalidArg
        else
            let count = int countU
            let bs = cap.Core.Backend.BlockSize
            let expectedPayload = int64 count * int64 bs
            if int64 (raw.Length - WriteHeaderBytes) <> expectedPayload then
                Err InvalidArg
            else
                match writeBlocks cap lba count raw WriteHeaderBytes with
                | Ok () -> Ok expectedPayload
                | Err e -> Err e

/// Pure RVal dispatch helper usable in both kernel and HOST_TEST builds.
let dispatchRVal (ownerId: int64) (cap: BlockCap) (methodName: string) (arg: CapRpc.RVal) : CapRpc.RVal * BlockCap option =
    match methodName, arg with
    | "info", CapRpc.REmpty ->
        match info cap with
        | Ok (struct (total, bs, mask)) ->
            let s = int64ToDec total + "|" + int64ToDec (int64 bs) + "|" + int64ToDec (int64 mask)
            (CapRpc.RText s, None)
        | Err e -> (CapRpc.RError (mapErrToCapRpc e), None)
    | "read", CapRpc.RText spec ->
        match parseColon2 spec with
        | None -> (CapRpc.RError rpcBadType, None)
        | Some (lba, cnt64) ->
            if cnt64 < 0L || cnt64 > int64 MaxRpcBlocks then
                (CapRpc.RError rpcBadType, None)
            else
                let count = int cnt64
                let bs = cap.Core.Backend.BlockSize
                let totalBytes = count * bs
                let dst = Array.zeroCreate<byte> totalBytes
                match readBlocks cap lba count dst 0 with
                | Ok () -> (CapRpc.RBytes dst, None)
                | Err e -> (CapRpc.RError (mapErrToCapRpc e), None)
    | "write", CapRpc.RBytes raw ->
        match handleWritePayload cap raw with
        | Ok n -> (CapRpc.RWord n, None)
        | Err e -> (CapRpc.RError (mapErrToCapRpc e), None)
    | "flush", CapRpc.REmpty ->
        match flush cap with
        | Ok () -> (CapRpc.RBool true, None)
        | Err e -> (CapRpc.RError (mapErrToCapRpc e), None)
    | "read_shm", CapRpc.RText spec ->
        match parseColon4 spec with
        | None -> (CapRpc.RError rpcBadType, None)
        | Some (lba, cnt64, shmHandle, shmOff) ->
            if cnt64 < 0L || cnt64 > int64 MaxRpcBlocks then
                (CapRpc.RError rpcBadType, None)
            else
                let count = int cnt64
                match readShmByHandle ownerId cap lba count shmHandle shmOff with
                | Ok () -> (CapRpc.RWord (int64 count * int64 (blockSize cap)), None)
                | Err e -> (CapRpc.RError (mapErrToCapRpc e), None)
    | "write_shm", CapRpc.RText spec ->
        match parseColon4 spec with
        | None -> (CapRpc.RError rpcBadType, None)
        | Some (lba, cnt64, shmHandle, shmOff) ->
            if cnt64 < 0L || cnt64 > int64 MaxRpcBlocks then
                (CapRpc.RError rpcBadType, None)
            else
                let count = int cnt64
                match writeShmByHandle ownerId cap lba count shmHandle shmOff with
                | Ok () -> (CapRpc.RWord (int64 count * int64 (blockSize cap)), None)
                | Err e -> (CapRpc.RError (mapErrToCapRpc e), None)
    | "attenuate_ro", CapRpc.REmpty ->
        match attenuateReadOnly cap with
        | Ok ro -> (CapRpc.REmpty, Some ro)
        | Err e -> (CapRpc.RError (mapErrToCapRpc e), None)
    | "info", _ | "read", _ | "write", _ | "flush", _ | "read_shm", _ | "write_shm", _ | "attenuate_ro", _ ->
        (CapRpc.RError rpcBadType, None)
    | _ ->
        (CapRpc.RError rpcUnknown, None)

#if !HOST_TEST
let private freezeChunk (data: byte[]) : FrozenBuf =
    let len = data.Length
    let h = bufAllocPrivate (len * 1<bytes>)
    if h = 0 then noFrozenBuf
    else
        let mutable off = 0
        while off < len do
            let n = min (len - off) (bufSpan h off)
            let p = bufAtPtr h off n
            let mutable i = 0
            while i < n do
                kWr8 p (i * 1<bytes>) (int data.[off + i])
                i <- i + 1
            off <- off + n
        bufSetLen h len
        let frozen = bufFreeze h
        if frozen = noFrozenBuf then bufRelease h
        frozen

let rec capRpcServiceForOwner (ownerId: int64) (cap: BlockCap) : CapRpc.Value =
    CapRpc.service "Block/1" [|
        CapRpc.methodOf 2 "info" CapRpc.emptyKind CapRpc.textKind (fun _ ->
            match info cap with
            | Ok (struct (total, bs, mask)) ->
                CapRpc.Text (int64ToDec total + "|" + int64ToDec (int64 bs) + "|" + int64ToDec (int64 mask))
            | Err e -> CapRpc.Error (mapErrToCapRpc e))
        CapRpc.methodOf 3 "read" CapRpc.textKind CapRpc.bytesKind (fun arg ->
            match arg with
            | CapRpc.Text spec ->
                match parseColon2 spec with
                | None -> CapRpc.Error CapRpc.badType
                | Some (lba, cnt64) ->
                    if cnt64 < 0L || cnt64 > int64 MaxRpcBlocks then
                        CapRpc.Error CapRpc.badType
                    else
                        let count = int cnt64
                        let totalBytes = count * cap.Core.Backend.BlockSize
                        let dst = Array.zeroCreate<byte> totalBytes
                        match readBlocks cap lba count dst 0 with
                        | Ok () ->
                            let frozen = freezeChunk dst
                            if frozen = noFrozenBuf then CapRpc.Error CapRpc.exhausted
                            else CapRpc.Bytes frozen
                        | Err e -> CapRpc.Error (mapErrToCapRpc e)
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 4 "write" CapRpc.bytesKind CapRpc.wordKind (fun arg ->
            match arg with
            | CapRpc.Bytes fb ->
                let len = bufFrozenLength fb
                if len < WriteHeaderBytes then
                    CapRpc.Error CapRpc.badType
                else
                    match bufFrozenBytes fb len with
                    | None -> CapRpc.Error CapRpc.badType
                    | Some raw ->
                        match handleWritePayload cap raw with
                        | Ok n -> CapRpc.Word n
                        | Err e -> CapRpc.Error (mapErrToCapRpc e)
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 5 "flush" CapRpc.emptyKind CapRpc.boolKind (fun _ ->
            match flush cap with
            | Ok () -> CapRpc.Bool true
            | Err e -> CapRpc.Error (mapErrToCapRpc e))
        CapRpc.methodOf 6 "read_shm" CapRpc.textKind CapRpc.wordKind (fun arg ->
            match arg with
            | CapRpc.Text spec ->
                match parseColon4 spec with
                | None -> CapRpc.Error CapRpc.badType
                | Some (lba, cnt64, shmHandle, shmOff) ->
                    if cnt64 < 0L || cnt64 > int64 MaxRpcBlocks then
                        CapRpc.Error CapRpc.badType
                    else
                        let count = int cnt64
                        match readShmByHandle ownerId cap lba count shmHandle shmOff with
                        | Ok () -> CapRpc.Word (int64 count * int64 (blockSize cap))
                        | Err e -> CapRpc.Error (mapErrToCapRpc e)
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 7 "write_shm" CapRpc.textKind CapRpc.wordKind (fun arg ->
            match arg with
            | CapRpc.Text spec ->
                match parseColon4 spec with
                | None -> CapRpc.Error CapRpc.badType
                | Some (lba, cnt64, shmHandle, shmOff) ->
                    if cnt64 < 0L || cnt64 > int64 MaxRpcBlocks then
                        CapRpc.Error CapRpc.badType
                    else
                        let count = int cnt64
                        match writeShmByHandle ownerId cap lba count shmHandle shmOff with
                        | Ok () -> CapRpc.Word (int64 count * int64 (blockSize cap))
                        | Err e -> CapRpc.Error (mapErrToCapRpc e)
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 8 "attenuate_ro" CapRpc.emptyKind CapRpc.objectKind (fun _ ->
            match attenuateReadOnly cap with
            | Ok ro -> capRpcServiceForOwner ownerId ro
            | Err e -> CapRpc.Error (mapErrToCapRpc e))
    |]

let capRpcService (cap: BlockCap) : CapRpc.Value =
    capRpcServiceForOwner 0L cap

/// Open a named GPT partition as a decoupled BlockCap (4 KiB logical blocks).
/// Waits up to `waitMs` ms for partition discovery to finish, returning
/// `Some (cap, cleanup)` so the caller revokes `cap` and releases the DMA
/// buffer and bdev handle on teardown, or `None` if unavailable.
let ofPartitionName (name: string) (waitMs: int64) : (BlockCap * (unit -> unit)) option =
    if waitMs > 0L then
        let scanLim = deadlineInMs (waitMs * 1L<ms>)
        while partScanDone = 0 && not (deadlinePassed scanLim) do
            syncUntil Never (deadlineInMs 10L<ms>) |> ignore
    let pi = partFindName name
    if pi < 0 then None
    else
        let h = bdevOpen pi
        if h = 0 then None
        else
            let bs = hBs h
            let dma = bdevBufAlloc DefaultBlockSize
            if (bs <> 512 && bs <> DefaultBlockSize) || dma = 0 then
                if dma <> 0 then bdevBufFree dma
                bdevClose h
                None
            else
                let spb4k = DefaultBlockSize / bs
                let total4k = (hBlocks64 h * int64 bs) / int64 DefaultBlockSize
                let writable = partWritable pi = 1
                let dmaPtr = bufAddrK (bufH dma)
                let backend : BlockBackend = {
                    BlockSize = DefaultBlockSize
                    TotalBlocks = total4k
                    ReadBlock = fun lba dst dstOff ->
                        if bdevIo64 h BDEV_READ (lba * int64 spb4k) spb4k dma 0 <> 0 then false
                        else
                            let mutable bi = 0
                            while bi < DefaultBlockSize do
                                dst.[dstOff + bi] <- byte (kRd8 dmaPtr (bi * 1<bytes>))
                                bi <- bi + 1
                            true
                    WriteBlock = fun lba src srcOff ->
                        if not writable then false
                        else
                            let mutable bi = 0
                            while bi < DefaultBlockSize do
                                kWr8 dmaPtr (bi * 1<bytes>) (int src.[srcOff + bi])
                                bi <- bi + 1
                            bdevIo64 h BDEV_WRITE (lba * int64 spb4k) spb4k dma 0 = 0
                    Flush = fun () ->
                        if not writable then false
                        else bdevFlush h = 0
                }
                let rights = if writable then fullRights else readOnlyRights
                match create backend rights with
                | Ok cap ->
                    let mutable cleaned = false
                    let cleanup () =
                        if not cleaned then
                            cleaned <- true
                            revoke cap
                            bdevBufFree dma
                            bdevClose h
                    putS "[BLOCK-CAP] attached partition "
                    putS name
                    putS " pi="
                    putd pi
                    putS " bs="
                    putd bs
                    putS " blocks4k="
                    putd (int total4k)
                    putS " wr="
                    putd (if writable then 1 else 0)
                    nl ()
                    Some (cap, cleanup)
                | Err _ ->
                    bdevBufFree dma
                    bdevClose h
                    None
#endif
