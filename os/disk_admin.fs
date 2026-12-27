module DiskAdmin

// ============================================================================
// DiskAdmin/1: capability-scoped disk administration service (os/disk_admin.fs).
//
// Strictly layered on BlockCap.BlockCap and DiskPart (no raw global state).
//
// Security invariants:
//   - Active `isRootDisk` cannot be opened RW or modified (Denied).
//   - `BDEV_READ_ONLY` media cannot be opened RW or modified (ReadOnly).
//   - Default views are attenuated read-only (BlockCap.attenuateReadOnly).
//   - Each DiskAdmin Session tracks all BlockCaps it mints; revoking the
//     session immediately calls BlockCap.revoke on every derived handle
//     (and all views attenuated from them).
//
// CapRpc "DiskAdmin/1" service:
//   Note: os/cap_rpc.fs reserves method IDs 0 (describe) and 1 (drop/release),
//   and Dinah RPC stubs enforce method > 1. Therefore the live CapRpc.service
//   exposes these methods on IDs 2..9 (matching by-name dispatch identically):
//     2 "list_disks"       (Empty -> Text)   : id|kind|mib|blkSize|ro|root|gpt|partCount
//     3 "inspect_disk"     (Word  -> Text)   : DISK / PART / FREE lines
//     4 "open_disk_ro"     (Word  -> Object) : attenuated RO Block/1 cap
//     5 "open_disk_rw"     (Word  -> Object) : revocable RW Block/1 cap
//     6 "init_gpt"         (Word  -> Word)   : 0 or negative error
//     7 "create_partition" (Text  -> Word)   : "diskId|startMiB|sizeMiB|typeKind|name"
//     8 "delete_partition" (Text  -> Word)   : "diskId|partIndex"
//     9 "format_fat32"     (Text  -> Word)   : "diskId|partIndex|label"
//
// Pure F# subset compatible with rbt-compiler; compiles under dotnet fsi with
// -d:HOST_TEST for host unit verification.
// ============================================================================

// Error codes returned by Word-returning mutating methods (negative).
[<Literal>]
let ErrRevoked = -1
[<Literal>]
let ErrNotFound = -2
[<Literal>]
let ErrInvalidArg = -3
[<Literal>]
let ErrDenied = -5
[<Literal>]
let ErrOverlap = -6
[<Literal>]
let ErrOutOfBounds = -7
[<Literal>]
let ErrBadGpt = -8
[<Literal>]
let ErrIo = -9

// CapRpc error codes matching os/cap_rpc.fs.
[<Literal>]
let private rpcClosed = 1
[<Literal>]
let private rpcUnknown = 2
[<Literal>]
let private rpcBadType = 3
[<Literal>]
let private rpcDenied = 5

type DiskKind =
    | KindNVMe
    | KindAHCI
    | KindUSB
    | KindVirtIO
    | KindSCSI
    | KindSDHCI
    | KindMemory

let diskKindName (k: DiskKind) : string =
    match k with
    | KindNVMe -> "NVMe"
    | KindAHCI -> "AHCI"
    | KindUSB -> "USB"
    | KindVirtIO -> "VirtIO"
    | KindSCSI -> "SCSI"
    | KindSDHCI -> "SDHCI"
    | KindMemory -> "Memory"

type DiskEntry = {
    Id: int
    Kind: DiskKind
    BlockSize: int
    TotalBlocks: int64
    ReadOnly: bool
    IsRootDisk: bool
    BaseCap: BlockCap.BlockCap
}

type Registry = {
    Disks: ResizeArray<DiskEntry>
}

type Session = {
    Registry: Registry
    mutable Revoked: bool
    DerivedCaps: ResizeArray<BlockCap.BlockCap>
}

let createRegistry () : Registry =
    { Disks = ResizeArray<DiskEntry>() }

let addBlockCap
    (reg: Registry)
    (id: int)
    (kind: DiskKind)
    (cap: BlockCap.BlockCap)
    (readOnly: bool)
    (isRootDisk: bool)
    : DiskPart.PartResult<DiskEntry> =
    match BlockCap.info cap with
    | BlockCap.Err e -> DiskPart.Err (DiskPart.BlockErr e)
    | BlockCap.Ok (struct (totalBlocks, bs, mask)) ->
        let effRo = readOnly || ((mask &&& BlockCap.RightWrite) = 0)
        let entry = {
            Id = id
            Kind = kind
            BlockSize = bs
            TotalBlocks = totalBlocks
            ReadOnly = effRo
            IsRootDisk = isRootDisk
            BaseCap = cap
        }
        reg.Disks.Add entry
        DiskPart.Ok entry

let ofMemoryDisk
    (reg: Registry)
    (id: int)
    (kind: DiskKind)
    (backing: byte[])
    (blockSize: int)
    (readOnly: bool)
    (isRootDisk: bool)
    : DiskPart.PartResult<DiskEntry> =
    let rights =
        if readOnly then BlockCap.readOnlyRights
        else BlockCap.fullRights
    match BlockCap.ofMemory backing blockSize rights with
    | BlockCap.Err e -> DiskPart.Err (DiskPart.BlockErr e)
    | BlockCap.Ok cap -> addBlockCap reg id kind cap readOnly isRootDisk

#if !HOST_TEST
let private kindOfBdev (k: int) : DiskKind =
    if k = BDEV_NVME then KindNVMe
    elif k = BDEV_AHCI then KindAHCI
    elif k = BDEV_USB then KindUSB
    elif k = BDEV_VIRTIO then KindVirtIO
    elif k = BDEV_SCSI then KindSCSI
    elif k = BDEV_SDHCI then KindSDHCI
    else KindMemory

/// Bridge a registered raw bdev device index into DiskAdmin.
/// Automatically strips write rights when BDEV_READ_ONLY is set or isRootDisk is true.
let ofRawBdev (reg: Registry) (devIndex: int) (isRootDisk: bool) : (DiskEntry * (unit -> unit)) option =
    if devIndex < 0 || devIndex >= bdevCount then None
    else
        let flags = bdevFlags devIndex
        let mediaRo = (flags &&& BDEV_READ_ONLY) <> 0
        let canWrite = (not mediaRo) && (not isRootDisk)
        let h = bdevOpenRaw devIndex canWrite
        if h = 0 then None
        else
            let bs = hBs h
            let total = hBlocks64 h
            let dma = bdevBufAlloc bs
            if dma = 0 then
                bdevClose h
                None
            else
                let dmaPtr = bufAddrK (bufH dma)
                let backend : BlockCap.BlockBackend = {
                    BlockSize = bs
                    TotalBlocks = total
                    ReadBlock = fun lba dst dstOff ->
                        if bdevIo64 h BDEV_READ lba 1 dma 0 <> 0 then false
                        else
                            let mutable bi = 0
                            while bi < bs do
                                dst.[dstOff + bi] <- byte (kRd8 dmaPtr (bi * 1<bytes>))
                                bi <- bi + 1
                            true
                    WriteBlock = fun lba src srcOff ->
                        if not canWrite then false
                        else
                            let mutable bi = 0
                            while bi < bs do
                                kWr8 dmaPtr (bi * 1<bytes>) (int src.[srcOff + bi])
                                bi <- bi + 1
                            bdevIo64 h BDEV_WRITE lba 1 dma 0 = 0
                    Flush = fun () ->
                        if not canWrite then false
                        else bdevFlush h = 0
                }
                let rights = if canWrite then BlockCap.fullRights else BlockCap.readOnlyRights
                match BlockCap.create backend rights with
                | BlockCap.Err _ ->
                    bdevBufFree dma
                    bdevClose h
                    None
                | BlockCap.Ok cap ->
                    match addBlockCap reg devIndex (kindOfBdev (bdevKind devIndex)) cap mediaRo isRootDisk with
                    | DiskPart.Err _ ->
                        BlockCap.revoke cap
                        bdevBufFree dma
                        bdevClose h
                        None
                    | DiskPart.Ok entry ->
                        let mutable closed = false
                        let cleanup () =
                            if not closed then
                                closed <- true
                                BlockCap.revoke cap
                                bdevBufFree dma
                                bdevClose h
                        Some (entry, cleanup)
#endif

let createSession (reg: Registry) : Session =
    { Registry = reg
      Revoked = false
      DerivedCaps = ResizeArray<BlockCap.BlockCap>() }

/// Immediately revoke this DiskAdmin session and ALL BlockCaps derived from it.
let revokeSession (sess: Session) : unit =
    sess.Revoked <- true
    let mutable i = 0
    while i < sess.DerivedCaps.Count do
        BlockCap.revoke sess.DerivedCaps.[i]
        i <- i + 1

// ============================================================================
// Pure string formatting / parsing helpers (rbtc-safe, zero globals)
// ============================================================================

let private i64ToDec (v: int64) : string =
    if v = 0L then "0"
    else
        let digits = "0123456789"
        let neg = v < 0L
        let mutable n = if neg then -v else v
        let buf = Array.zeroCreate<char> 24
        let mutable pos = 0
        while n > 0L do
            buf.[pos] <- digits.[int (n % 10L)]
            pos <- pos + 1
            n <- n / 10L
        let mutable out = if neg then "-" else ""
        let mutable i = pos - 1
        while i >= 0 do
            out <- out + string buf.[i]
            i <- i - 1
        out

let private intToDec (v: int) : string = i64ToDec (int64 v)

let private parseDecI64 (s: string) : int64 option =
    if isNull s || s.Length = 0 then None
    else
        let neg = s.[0] = '-'
        let start = if neg then 1 else 0
        if start >= s.Length then None
        else
            let mutable acc = 0L
            let mutable ok = true
            let mutable i = start
            while i < s.Length && ok do
                let c = int s.[i]
                if c < 48 || c > 57 then ok <- false
                else
                    let d = int64 (c - 48)
                    if acc > (0x7FFFFFFFFFFFFFFFL - d) / 10L then ok <- false
                    else acc <- acc * 10L + d
                i <- i + 1
            if not ok then None
            else Some (if neg then -acc else acc)

let private splitPipe (s: string) : string[] =
    if isNull s then [||]
    else
        let out = ResizeArray<string>()
        let mutable cur = ""
        let mutable i = 0
        while i < s.Length do
            if s.[i] = '|' then
                out.Add cur
                cur <- ""
            else
                cur <- cur + string s.[i]
            i <- i + 1
        out.Add cur
        out.ToArray()

let private findDisk (sess: Session) (diskId: int) : DiskEntry option =
    let mutable found : DiskEntry option = None
    let mutable i = 0
    while i < sess.Registry.Disks.Count && found.IsNone do
        let d = sess.Registry.Disks.[i]
        if d.Id = diskId then found <- Some d
        i <- i + 1
    found

let private diskMiB (d: DiskEntry) : int64 =
    (d.TotalBlocks * int64 d.BlockSize) / (1024L * 1024L)

let private mapPartErrToWord (e: DiskPart.PartError) : int =
    match e with
    | DiskPart.BlockErr BlockCap.Revoked -> ErrRevoked
    | DiskPart.BlockErr BlockCap.Denied -> ErrDenied
    | DiskPart.BlockErr BlockCap.ReadOnly -> ErrDenied
    | DiskPart.BlockErr BlockCap.OutOfBounds -> ErrOutOfBounds
    | DiskPart.BlockErr BlockCap.InvalidArg -> ErrInvalidArg
    | DiskPart.BlockErr _ -> ErrIo
    | DiskPart.InvalidArg -> ErrInvalidArg
    | DiskPart.BadSignature | DiskPart.BadHeaderCrc | DiskPart.BadEntryCrc | DiskPart.BackupMismatch -> ErrBadGpt
    | DiskPart.DiskTooSmall | DiskPart.OutOfBounds | DiskPart.NoSpace -> ErrOutOfBounds
    | DiskPart.Overlap -> ErrOverlap
    | DiskPart.TableFull -> ErrOutOfBounds
    | DiskPart.NotFound -> ErrNotFound
    | DiskPart.FsError _ -> ErrIo

// Wrap a DiskEntry's BaseCap in an independent BlockCore so revoking one
// session invalidates every handle derived from that session without
// disturbing other sessions or the underlying registry.
let private mintSessionCap (sess: Session) (d: DiskEntry) (rights: BlockCap.BlockRights) : BlockCap.BlockResult<BlockCap.BlockCap> =
    if sess.Revoked then BlockCap.Err BlockCap.Revoked
    else
        let backend : BlockCap.BlockBackend = {
            BlockSize = d.BlockSize
            TotalBlocks = d.TotalBlocks
            ReadBlock = fun lba dst dstOff ->
                match BlockCap.readBlocks d.BaseCap lba 1 dst dstOff with
                | BlockCap.Ok () -> true
                | BlockCap.Err _ -> false
            WriteBlock = fun lba src srcOff ->
                match BlockCap.writeBlocks d.BaseCap lba 1 src srcOff with
                | BlockCap.Ok () -> true
                | BlockCap.Err _ -> false
            Flush = fun () ->
                match BlockCap.flush d.BaseCap with
                | BlockCap.Ok () -> true
                | BlockCap.Err _ -> false
        }
        match BlockCap.create backend rights with
        | BlockCap.Err e -> BlockCap.Err e
        | BlockCap.Ok cap ->
            sess.DerivedCaps.Add cap
            BlockCap.Ok cap

// ============================================================================
// DiskAdmin operations (shared by direct F# API, dispatchRVal, CapRpc service)
// ============================================================================

/// Default attenuated read-only view for any disk.
let openDiskRo (sess: Session) (diskId: int) : BlockCap.BlockResult<BlockCap.BlockCap> =
    if sess.Revoked then BlockCap.Err BlockCap.Revoked
    else
        match findDisk sess diskId with
        | None -> BlockCap.Err BlockCap.InvalidArg
        | Some d ->
            match mintSessionCap sess d BlockCap.readOnlyRights with
            | BlockCap.Err e -> BlockCap.Err e
            | BlockCap.Ok cap ->
                match BlockCap.attenuateReadOnly cap with
                | BlockCap.Ok ro -> BlockCap.Ok ro
                | BlockCap.Err e -> BlockCap.Err e

/// Revocable read-write handle. Rejects active root disk (Denied) and RO media (ReadOnly).
let openDiskRw (sess: Session) (diskId: int) : BlockCap.BlockResult<BlockCap.BlockCap> =
    if sess.Revoked then BlockCap.Err BlockCap.Revoked
    else
        match findDisk sess diskId with
        | None -> BlockCap.Err BlockCap.InvalidArg
        | Some d ->
            if d.IsRootDisk then BlockCap.Err BlockCap.Denied
            elif d.ReadOnly then BlockCap.Err BlockCap.ReadOnly
            else mintSessionCap sess d BlockCap.fullRights

let listDisks (sess: Session) : Result<string, int> =
    if sess.Revoked then Error rpcDenied
    else
        let mutable out = ""
        let mutable i = 0
        while i < sess.Registry.Disks.Count do
            let d = sess.Registry.Disks.[i]
            let (hasGpt, partCnt) =
                match BlockCap.attenuateReadOnly d.BaseCap with
                | BlockCap.Err _ -> (false, 0)
                | BlockCap.Ok ro ->
                    match DiskPart.parseDisk ro with
                    | DiskPart.Ok tbl -> (true, tbl.Partitions.Length)
                    | DiskPart.Err _ -> (false, 0)
            let line =
                intToDec d.Id
                + "|" + diskKindName d.Kind
                + "|" + i64ToDec (diskMiB d)
                + "|" + intToDec d.BlockSize
                + "|" + (if d.ReadOnly then "1" else "0")
                + "|" + (if d.IsRootDisk then "1" else "0")
                + "|" + (if hasGpt then "1" else "0")
                + "|" + intToDec partCnt
            if out.Length > 0 then out <- out + "\n"
            out <- out + line
            i <- i + 1
        Ok out

let inspectDisk (sess: Session) (diskId: int) : Result<string, int> =
    if sess.Revoked then Error rpcDenied
    else
        match findDisk sess diskId with
        | None -> Error rpcUnknown
        | Some d ->
            match BlockCap.attenuateReadOnly d.BaseCap with
            | BlockCap.Err _ -> Error rpcDenied
            | BlockCap.Ok ro ->
                match DiskPart.parseDisk ro with
                | DiskPart.Err _ ->
                    Ok ("DISK|" + intToDec d.Id
                        + "|" + diskKindName d.Kind
                        + "|" + i64ToDec (diskMiB d)
                        + "|" + intToDec d.BlockSize
                        + "|" + (if d.ReadOnly then "1" else "0")
                        + "|" + (if d.IsRootDisk then "1" else "0")
                        + "|0|0|0")
                | DiskPart.Ok tbl ->
                    let mutable out =
                        "DISK|" + intToDec d.Id
                        + "|" + diskKindName d.Kind
                        + "|" + i64ToDec (diskMiB d)
                        + "|" + intToDec d.BlockSize
                        + "|" + (if d.ReadOnly then "1" else "0")
                        + "|" + (if d.IsRootDisk then "1" else "0")
                        + "|1|" + i64ToDec tbl.FirstUsableLba
                        + "|" + i64ToDec tbl.LastUsableLba
                    let mutable pi = 0
                    while pi < tbl.Partitions.Length do
                        let p = tbl.Partitions.[pi]
                        let szMiB = (p.LastLba - p.FirstLba + 1L) / DiskPart.SectorsPerMiB
                        out <-
                            out + "\nPART|"
                            + intToDec p.Index
                            + "|" + p.Name
                            + "|" + DiskPart.partTypeName p.Type
                            + "|" + i64ToDec p.FirstLba
                            + "|" + i64ToDec p.LastLba
                            + "|" + i64ToDec szMiB
                        pi <- pi + 1
                    let exts = DiskPart.freeExtents tbl
                    let mutable ei = 0
                    while ei < exts.Length do
                        let e = exts.[ei]
                        let szMiB = (e.LastLba - e.FirstLba + 1L) / DiskPart.SectorsPerMiB
                        if szMiB > 0L then
                            out <-
                                out + "\nFREE|"
                                + i64ToDec e.FirstLba
                                + "|" + i64ToDec e.LastLba
                                + "|" + i64ToDec szMiB
                        ei <- ei + 1
                    Ok out

let private withWritableDisk (sess: Session) (diskId: int) (fn: BlockCap.BlockCap -> int) : int =
    if sess.Revoked then ErrRevoked
    else
        match findDisk sess diskId with
        | None -> ErrNotFound
        | Some d ->
            if d.IsRootDisk || d.ReadOnly then ErrDenied
            else
                match BlockCap.info d.BaseCap with
                | BlockCap.Err BlockCap.Revoked -> ErrRevoked
                | BlockCap.Err _ -> ErrDenied
                | BlockCap.Ok (struct (_, _, mask)) ->
                    if (mask &&& BlockCap.RightWrite) = 0 then ErrDenied
                    else fn d.BaseCap

let initGpt (sess: Session) (diskId: int) : int =
    withWritableDisk sess diskId (fun cap ->
        match DiskPart.initGpt cap with
        | DiskPart.Ok _ -> 0
        | DiskPart.Err e -> mapPartErrToWord e)

let createPartitionSpec (sess: Session) (spec: string) : int =
    let fields = splitPipe spec
    if fields.Length < 5 then ErrInvalidArg
    else
        match parseDecI64 fields.[0], parseDecI64 fields.[1], parseDecI64 fields.[2], DiskPart.parsePartType fields.[3] with
        | Some diskId, Some startMiB, Some sizeMiB, Some pType ->
            let name = fields.[4]
            withWritableDisk sess (int diskId) (fun cap ->
                match DiskPart.createPartition cap startMiB sizeMiB pType name with
                | DiskPart.Ok idx -> idx
                | DiskPart.Err e -> mapPartErrToWord e)
        | _ -> ErrInvalidArg

let deletePartitionSpec (sess: Session) (spec: string) : int =
    let fields = splitPipe spec
    if fields.Length <> 2 then ErrInvalidArg
    else
        match parseDecI64 fields.[0], parseDecI64 fields.[1] with
        | Some diskId, Some partIdx ->
            withWritableDisk sess (int diskId) (fun cap ->
                match DiskPart.deletePartition cap (int partIdx) with
                | DiskPart.Ok () -> 0
                | DiskPart.Err e -> mapPartErrToWord e)
        | _ -> ErrInvalidArg

let formatFat32Spec (sess: Session) (spec: string) : int =
    let fields = splitPipe spec
    if fields.Length < 3 then ErrInvalidArg
    else
        match parseDecI64 fields.[0], parseDecI64 fields.[1] with
        | Some diskId, Some partIdx ->
            let label = fields.[2]
            withWritableDisk sess (int diskId) (fun cap ->
                match DiskPart.parseDisk cap with
                | DiskPart.Err e -> mapPartErrToWord e
                | DiskPart.Ok tbl ->
                    let mutable found : DiskPart.GptPartition option = None
                    let mutable i = 0
                    while i < tbl.Partitions.Length && found.IsNone do
                        if tbl.Partitions.[i].Index = int partIdx then
                            found <- Some tbl.Partitions.[i]
                        i <- i + 1
                    match found with
                    | None -> ErrNotFound
                    | Some p ->
                        let secs = p.LastLba - p.FirstLba + 1L
                        match DiskPart.fat32Format cap p.FirstLba secs label with
                        | DiskPart.Ok () -> 0
                        | DiskPart.Err e -> mapPartErrToWord e)
        | _ -> ErrInvalidArg

// ============================================================================
// Pure RVal dispatch helper usable in both kernel and HOST_TEST builds
// ============================================================================

let dispatchRVal (sess: Session) (methodName: string) (arg: CapRpc.RVal) : CapRpc.RVal * BlockCap.BlockCap option =
    match methodName, arg with
    | "list_disks", CapRpc.REmpty ->
        match listDisks sess with
        | Ok s -> (CapRpc.RText s, None)
        | Error e -> (CapRpc.RError e, None)
    | "inspect_disk", CapRpc.RWord diskId ->
        match inspectDisk sess (int diskId) with
        | Ok s -> (CapRpc.RText s, None)
        | Error e -> (CapRpc.RError e, None)
    | "open_disk_ro", CapRpc.RWord diskId ->
        match openDiskRo sess (int diskId) with
        | BlockCap.Ok cap -> (CapRpc.REmpty, Some cap)
        | BlockCap.Err e -> (CapRpc.RError (BlockCap.mapErrToCapRpc e), None)
    | "open_disk_rw", CapRpc.RWord diskId ->
        match openDiskRw sess (int diskId) with
        | BlockCap.Ok cap -> (CapRpc.REmpty, Some cap)
        | BlockCap.Err e -> (CapRpc.RError (BlockCap.mapErrToCapRpc e), None)
    | "init_gpt", CapRpc.RWord diskId ->
        (CapRpc.RWord (int64 (initGpt sess (int diskId))), None)
    | "create_partition", CapRpc.RText spec ->
        (CapRpc.RWord (int64 (createPartitionSpec sess spec)), None)
    | "delete_partition", CapRpc.RText spec ->
        (CapRpc.RWord (int64 (deletePartitionSpec sess spec)), None)
    | "format_fat32", CapRpc.RText spec ->
        (CapRpc.RWord (int64 (formatFat32Spec sess spec)), None)
    | "list_disks", _ | "inspect_disk", _ | "open_disk_ro", _ | "open_disk_rw", _
    | "init_gpt", _ | "create_partition", _ | "delete_partition", _ | "format_fat32", _ ->
        (CapRpc.RError rpcBadType, None)
    | _ ->
        (CapRpc.RError rpcUnknown, None)

#if !HOST_TEST
let capRpcServiceForOwner (ownerId: int64) (sess: Session) : CapRpc.Value =
    CapRpc.serviceWithDrop "DiskAdmin/1" (fun () -> revokeSession sess) [|
        CapRpc.methodOf 2 "list_disks" CapRpc.emptyKind CapRpc.textKind (fun _ ->
            match listDisks sess with
            | Ok s -> CapRpc.Text s
            | Error e -> CapRpc.Error e)
        CapRpc.methodOf 3 "inspect_disk" CapRpc.wordKind CapRpc.textKind (fun arg ->
            match arg with
            | CapRpc.Word diskId ->
                match inspectDisk sess (int diskId) with
                | Ok s -> CapRpc.Text s
                | Error e -> CapRpc.Error e
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 4 "open_disk_ro" CapRpc.wordKind CapRpc.objectKind (fun arg ->
            match arg with
            | CapRpc.Word diskId ->
                match openDiskRo sess (int diskId) with
                | BlockCap.Ok cap -> BlockCap.capRpcServiceForOwner ownerId cap
                | BlockCap.Err e -> CapRpc.Error (BlockCap.mapErrToCapRpc e)
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 5 "open_disk_rw" CapRpc.wordKind CapRpc.objectKind (fun arg ->
            match arg with
            | CapRpc.Word diskId ->
                match openDiskRw sess (int diskId) with
                | BlockCap.Ok cap -> BlockCap.capRpcServiceForOwner ownerId cap
                | BlockCap.Err e -> CapRpc.Error (BlockCap.mapErrToCapRpc e)
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 6 "init_gpt" CapRpc.wordKind CapRpc.wordKind (fun arg ->
            match arg with
            | CapRpc.Word diskId -> CapRpc.Word (int64 (initGpt sess (int diskId)))
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 7 "create_partition" CapRpc.textKind CapRpc.wordKind (fun arg ->
            match arg with
            | CapRpc.Text spec -> CapRpc.Word (int64 (createPartitionSpec sess spec))
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 8 "delete_partition" CapRpc.textKind CapRpc.wordKind (fun arg ->
            match arg with
            | CapRpc.Text spec -> CapRpc.Word (int64 (deletePartitionSpec sess spec))
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 9 "format_fat32" CapRpc.textKind CapRpc.wordKind (fun arg ->
            match arg with
            | CapRpc.Text spec -> CapRpc.Word (int64 (formatFat32Spec sess spec))
            | _ -> CapRpc.Error CapRpc.badType)
    |]

let capRpcService (sess: Session) : CapRpc.Value =
    capRpcServiceForOwner 0L sess
#endif
