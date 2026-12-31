[<AutoOpen>]
module NtServices

type DesktopKey = Released | GuestKey | RestartKey
type DesktopExit = Active | Closing | GracefulRestart | ForceRestart | DisplayLost

type DesktopScreen = {
    Client: RawSurface.Client
    // F11 and F12 restart the engine only in the paired diagnostic desktop.
    DiagnosticKeys: bool
    mutable F11: DesktopKey
    mutable F12: DesktopKey
    mutable Exit: DesktopExit
    Pending: int[]
    mutable Head: int
    mutable Count: int
}

let desktopScreen diagnosticKeys client =
    let queue = Array.zeroCreate 128
    let focused = RawSurface.takeInitialFocus client
    if focused then queue.[0] <- 0x05000001
    { Client = client; DiagnosticKeys = diagnosticKeys
      F11 = Released; F12 = Released; Exit = Active
      Pending = queue; Head = 0; Count = if focused then 1 else 0 }

// Without diagnostic keys, F11 and F12 are ordinary guest input. With them,
// bind on first make, not repeats or break. Releasing the modifier first
// must not turn a guest chord into a host command. Focus loss cancels both.
// Returns the next key owners and exit state, and the word for the guest.
let desktopInputPolicy diagnosticKeys f11 f12 exit mods word : struct (DesktopKey * DesktopKey * DesktopExit * int) =
    match word with
    | 0x01010057 | 0x01020057 | 0x01000057
    | 0x01010058 | 0x01020058 | 0x01000058 ->
        if not diagnosticKeys then struct (f11, f12, exit, word)
        else
            let force = word &&& 0xffff = 0x57
            let key = if force then f11 else f12
            let edge = (word >>> 16) &&& 3
            let owner =
                if edge = 1 && key = Released then
                    if mods = 0 then RestartKey else GuestKey
                else key
            let next = if edge = 0 then Released else owner
            let nextF11 = if force then next else f11
            let nextF12 = if force then f12 else next
            if owner = GuestKey then struct (nextF11, nextF12, exit, word)
            elif owner <> RestartKey || edge <> 0 then struct (nextF11, nextF12, exit, 0)
            // Forced restart never crosses the guest ABI, not even as CLOSE.
            elif force then struct (nextF11, nextF12, ForceRestart, 0)
            else struct (nextF11, nextF12, GracefulRestart, 0x06000000)
    | 0x05000000 -> struct (Released, Released, exit, word)
    | 0x06000000 -> struct (f11, f12, Closing, word)
    | -1 -> struct (f11, f12, DisplayLost, 0)
    | _ -> struct (f11, f12, exit, word)

let private desktopInput (display: DesktopScreen) (input: RawSurface.RawInput) =
    let struct (f11, f12, exit, word) =
        desktopInputPolicy display.DiagnosticKeys display.F11 display.F12 display.Exit input.Mods input.Scalar
    display.F11 <- f11
    display.F12 <- f12
    display.Exit <- exit
    word

// Multiplex the display with pager requests so diagnostic F11 also stops an engine
// which isn't polling. Keep guest events in order; apply backpressure
// rather than dropping key releases or looking past a close.
let desktopInputReady = -3

let desktopRequests (display: DesktopScreen) requests =
    let input = RawSurface.inputEvent display.Client (fun event ->
        let word = desktopInput display event
        if word <> 0 then
            display.Pending.[(display.Head + display.Count) % display.Pending.Length] <- word
            display.Count <- display.Count + 1
        desktopInputReady)
    Choose (requests, input)

let desktopWatching (display: DesktopScreen) =
    display.Exit = Active && display.Count < display.Pending.Length

let desktopWait (display: DesktopScreen) deadline =
    if display.Count = 0 then desktopInput display (RawSurface.pollUntil display.Client deadline)
    else
        let word = display.Pending.[display.Head]
        display.Head <- (display.Head + 1) % display.Pending.Length
        display.Count <- display.Count - 1
        word

type DesktopDisk = {
    Capacity: int64
    ReadSector: int64 -> BufH -> bool
    WriteSector: int64 -> BufH -> bool
    Flush: unit -> bool
}

/// Direct multi-sector bulk disk capability transferring whole extents
/// (1..desktopMaxBulkSectors sectors) directly into/from a caller-owned
/// contiguous shared BufH grant with zero 4 KB exchange-frame chunking
/// and zero desktopStageCopy.
type DesktopBulkDisk = {
    BulkCapacity: int64
    BulkRead: int64 -> int -> BufH -> bool
    BulkWrite: int64 -> int -> BufH -> bool
    BulkFlush: unit -> bool
}

// Maximum sectors transferred in one zero-copy bulk extent grant (128 KiB / 512 B = 256).
let desktopMaxBulkSectors = int (HV_DISK_STAGE / HV_DISK_SECTOR)

// A window is one installation read of up to 64 sectors into the stage, handed
// out in order through the one-page exchange, 8 sectors at a time (legacy path),
// or directly into a caller-shared bulk BufH with 0 copies (zero-copy fast path).
let private desktopWindowSectors = 64
let private desktopPageSectors = 8

// Installation media keeps only its read capability; there is no write or
// flush here for a request to reach. The Window fields describe the part of
// the last window not yet handed out; WindowLeft is zero if there is none.
// Copies of an environment share this record, so they share its state too.
type DesktopInstall = private {
    InstallCapacity: int64
    InstallRead: int64 -> int -> BufH -> bool // first sector, count, stage
    InstallLive: unit -> bool                 // may staged data be handed out?
    mutable WindowStage: BufH
    mutable WindowNext: int64                 // installation LBA
    mutable WindowAt: int                     // sector within the stage
    mutable WindowLeft: int
}

// The legacy hive and profile slices exist only to be migrated from. Like the
// installation they keep no write or flush; writable storage is CowFs.
type DesktopLegacy = private {
    LegacyCapacity: int64
    LegacyRead: int64 -> BufH -> bool
}

type DesktopEnvironment = private {
    Disk: DesktopDisk option
    BulkDisk: DesktopBulkDisk option
    Hive: DesktopLegacy option
    Profile: DesktopLegacy option
    Install: DesktopInstall option
    Vfs: NtVfsBridge.NtVfsSession option
    Stage: BufH
    Buffer: KPtr      // null unless a usable stage is bound
    StageSectors: int // whole sectors in the bound stage
}

let private desktopLegacy (disk: DesktopDisk) : DesktopLegacy =
    { LegacyCapacity = disk.Capacity; LegacyRead = disk.ReadSector }

/// The hive's write and flush are dropped here; only the disk stays writable.
let desktopEnvironment (disk: DesktopDisk option) (hive: DesktopDisk option) : DesktopEnvironment =
    let legacy =
        match hive with
        | Some source -> Some (desktopLegacy source)
        | None -> None
    { Disk = disk; BulkDisk = None; Hive = legacy; Profile = None; Install = None
      Vfs = None; Stage = 0<bufh>; Buffer = kptrNull; StageSectors = 0 }

/// Attach a zero-copy multi-sector bulk disk provider (up to 128 KiB per extent)
/// so multi-sector I/O transfers directly via shared BufH grants without 4 KB chunking.
let desktopAttachBulkDisk (env: DesktopEnvironment) (bulk: DesktopBulkDisk option) : DesktopEnvironment =
    { env with BulkDisk = bulk }

let private desktopWindowDrop (media: DesktopInstall) : unit =
    media.WindowStage <- 0<bufh>
    media.WindowNext <- 0L
    media.WindowAt <- 0
    media.WindowLeft <- 0

/// Forget any installation window still being handed out. Call this between
/// engines, so that one never continues a read started by another.
let desktopDiskReset (env: DesktopEnvironment) : unit =
    match env.Install with
    | Some media -> desktopWindowDrop media
    | None -> ()

/// Attach the optional private media. A slice outside its size limit is
/// treated as absent. The profile loses its write and flush here; the
/// installation never had them.
let desktopAttachMedia (env: DesktopEnvironment) (profile: DesktopDisk option)
                       (install: DesktopInstall option) : DesktopEnvironment =
    desktopDiskReset env
    let legacy =
        match profile with
        | Some disk when NtVfsBridge.profileCapacityOk disk.Capacity -> Some (desktopLegacy disk)
        | _ -> None
    let readable =
        match install with
        | Some media when NtVfsBridge.installCapacityOk media.InstallCapacity ->
            desktopWindowDrop media
            Some media
        | _ -> None
    { env with Profile = legacy; Install = readable }

/// Attach a capability-scoped NT VFS session to this desktop environment.
let desktopAttachVfs (env: DesktopEnvironment) (vfs: NtVfsBridge.NtVfsSession) : DesktopEnvironment =
    { env with Vfs = Some vfs }

/// Read the attached capability-scoped NT VFS session, if any.
let desktopVfs (env: DesktopEnvironment) : NtVfsBridge.NtVfsSession option =
    env.Vfs

/// Close the attached NT VFS session and all of its open handles cleanly
/// without touching any ambient VFS authority.
let desktopCloseVfs (env: DesktopEnvironment) : unit =
    match env.Vfs with
    | Some vfs -> NtVfsBridge.closeSession vfs
    | None -> ()

let desktopBlockSlice port first count =
    if first < 0L || count <= 0L || count > hvDiskCapacity port - first then None
    else
        let transfer op lba stage =
            lba >= 0L && lba < count && hvDiskIo port op (first + lba) 1 (bufRaw stage)
        Some { Capacity = count
               ReadSector = transfer HV_DISK_READ
               WriteSector = transfer HV_DISK_WRITE
               Flush = fun () -> hvDiskIo port HV_DISK_FLUSH 0L 0 0 }

/// Zero-copy multi-sector bulk disk slice transferring 1..desktopMaxBulkSectors
/// sectors directly into/from a caller-owned contiguous shared BufH grant in
/// a single hvDiskIo call — eliminating 4 KB exchange-page chunking and copies.
let desktopBlockBulkSlice port first count : DesktopBulkDisk option =
    if first < 0L || count <= 0L || count > hvDiskCapacity port - first then None
    else
        let transfer op (lba: int64) (sectors: int) (sharedBuf: BufH) =
            let raw = bufRaw sharedBuf
            sectors >= 1 && sectors <= desktopMaxBulkSectors &&
            lba >= 0L && lba <= count - int64 sectors &&
            raw <> 0 && bufIsContig raw = 1 && bufLen raw >= sectors * int HV_DISK_SECTOR &&
            hvDiskIo port op (first + lba) sectors raw
        Some { BulkCapacity = count
               BulkRead = transfer HV_DISK_READ
               BulkWrite = transfer HV_DISK_WRITE
               BulkFlush = fun () -> hvDiskIo port HV_DISK_FLUSH 0L 0 0 }

/// A read-only installation slice. Each read is exactly one provider request
/// for 1..64 sectors, into a contiguous stage that can hold all of them.
let desktopInstallSlice port first count : DesktopInstall option =
    if first < 0L || count <= 0L || count > hvDiskCapacity port - first then None
    else
        let read (lba: int64) (sectors: int) (stage: BufH) =
            let raw = bufRaw stage
            sectors >= 1 && sectors <= desktopWindowSectors &&
            // Subtracting from the positive count cannot overflow.
            lba >= 0L && lba <= count - int64 sectors &&
            raw <> 0 && bufIsContig raw = 1 && bufLen raw >= sectors * int HV_DISK_SECTOR &&
            hvDiskIo port HV_DISK_READ (first + lba) sectors raw
        Some { InstallCapacity = count
               InstallRead = read
               InstallLive = fun () -> hvDiskWindowLive port
               WindowStage = 0<bufh>; WindowNext = 0L; WindowAt = 0; WindowLeft = 0 }

// Adapt 4 KiB block callbacks (e.g. a BlockLease grant) to a 512-byte DesktopDisk.
// Transfers directly between the single 4 KiB block buffer and the stage KPtr,
// eliminating the intermediate 512-byte scratch byte[] copy.
let desktopDiskFromBlocks
    (blockCount: int64)
    (read4k: int64 -> byte[] -> int -> bool)
    (write4k: int64 -> byte[] -> int -> bool)
    (flush: unit -> bool)
    : DesktopDisk =
    let maxBlocks = 0x7FFFFFFFFFFFFFFFL / int64 NtVfsBridge.sectorsPerBlock
    let sectorCount =
        if blockCount <= 0L || blockCount > maxBlocks then 0L
        else blockCount * int64 NtVfsBridge.sectorsPerBlock
    let blockBuf = Array.zeroCreate<byte> NtVfsBridge.blockBytes
    let readSector lba (stage: BufH) =
        let raw = bufRaw stage
        let dst = bufAddrK stage
        if lba < 0L || lba >= sectorCount || raw = 0 || kIsNull dst ||
           bufIsContig raw <> 1 || bufLen raw < NtVfsBridge.ntSectorBytes then false
        else
            let blockIdx = lba / int64 NtVfsBridge.sectorsPerBlock
            let inBlockOff = int (lba % int64 NtVfsBridge.sectorsPerBlock) * NtVfsBridge.ntSectorBytes
            if not (read4k blockIdx blockBuf 0) then false
            else
                for i = 0 to NtVfsBridge.ntSectorBytes - 1 do
                    kWr8 dst (i * 1<bytes>) (int blockBuf.[inBlockOff + i])
                true
    let writeSector lba (stage: BufH) =
        let raw = bufRaw stage
        let src = bufAddrK stage
        if lba < 0L || lba >= sectorCount || raw = 0 || kIsNull src ||
           bufIsContig raw <> 1 || bufLen raw < NtVfsBridge.ntSectorBytes then false
        else
            let blockIdx = lba / int64 NtVfsBridge.sectorsPerBlock
            let inBlockOff = int (lba % int64 NtVfsBridge.sectorsPerBlock) * NtVfsBridge.ntSectorBytes
            if not (read4k blockIdx blockBuf 0) then false
            else
                for i = 0 to NtVfsBridge.ntSectorBytes - 1 do
                    blockBuf.[inBlockOff + i] <- byte (kRd8 src (i * 1<bytes>))
                write4k blockIdx blockBuf 0
    let flushDisk () =
        if sectorCount <= 0L then false
        else flush ()
    { Capacity = sectorCount
      ReadSector = readSector
      WriteSector = writeSector
      Flush = flushDisk }

// Adapt a capability-scoped BlockLease.SessionGrant directly to a 512-byte DesktopDisk.
let desktopDiskFromBlockGrant (grant: BlockLease.SessionGrant) : DesktopDisk =
    let blocks =
        match BlockLease.capacity grant with
        | BlockLease.Ok n when n > 0 -> int64 n
        | _ -> 0L
    let read4k (blockIdx: int64) (dst: byte[]) (dstOff: int) =
        if blockIdx < 0L || blockIdx > int64 System.Int32.MaxValue then false
        else
            match BlockLease.readBlock grant (int blockIdx) dst dstOff with
            | BlockLease.Ok () -> true
            | BlockLease.Err _ -> false
    let write4k (blockIdx: int64) (src: byte[]) (srcOff: int) =
        if blockIdx < 0L || blockIdx > int64 System.Int32.MaxValue then false
        else
            match BlockLease.writeBlock grant (int blockIdx) src srcOff with
            | BlockLease.Ok () -> true
            | BlockLease.Err _ -> false
    let flush4k () =
        match BlockLease.flush grant with
        | BlockLease.Ok () -> true
        | BlockLease.Err _ -> false
    desktopDiskFromBlocks blocks read4k write4k flush4k

let private desktopStageUsable (stage: int) : bool =
    stage <> 0 && bufIsContig stage = 1 && bufLen stage >= int HV_DISK_SECTOR &&
    not (kIsNull (bufAddrPtr stage))

// Zero if no contiguous buffer of this size is available.
let private desktopStageTry (bytes: int) : int =
    let stage = bufAllocTry bytes
    if desktopStageUsable stage then stage
    else
        if stage <> 0 then bufRelease stage
        0

/// Allocate a stage for a desktop with installation media: a whole window if
/// possible, else one page, which offers only the 1..8 sector reads. Zero if
/// neither is available. The caller owns the result, and must keep it until
/// the disk provider has retired.
let desktopMediaStage () : int =
    let window = desktopStageTry (desktopWindowSectors * int HV_DISK_SECTOR)
    if window <> 0 then window
    else desktopStageTry (desktopPageSectors * int HV_DISK_SECTOR)

// The bound caller owns and retains this contiguous sector staging buffer.
// Only its grant, never the NT exchange frame, goes to the disk provider.
// Without at least one contiguous sector nothing is bound, so all I/O fails.
let desktopDiskBind (env: DesktopEnvironment) (stage: int) : DesktopEnvironment =
    desktopDiskReset env
    if desktopStageUsable stage then
        let handle = bufH stage
        { env with Stage = handle; Buffer = bufAddrK handle
                   StageSectors = bufLen stage / int HV_DISK_SECTOR }
    else { env with Stage = 0<bufh>; Buffer = kptrNull; StageSectors = 0 }

// Copy staged sectors to the exchange frame, or elide the copy completely (0 copies)
// when exchange directly aliases the shared stage window at that offset.
let private desktopStageCopy (env: DesktopEnvironment) (exchange: KPtr) (at: int) (count: int) : unit =
    let src = kAdd env.Buffer (at * HV_DISK_SECTOR)
    if exchange <> src then
        kCopy exchange src (count * HV_DISK_SECTOR)

let private desktopSharedBufValid (sharedBuf: BufH) (sectors: int) : bool =
    let raw = bufRaw sharedBuf
    sectors >= 1 && raw <> 0 && bufIsContig raw = 1 &&
    not (kIsNull (bufAddrK sharedBuf)) && bufLen raw >= sectors * int HV_DISK_SECTOR

/// Zero-copy bulk disk read: transfers 1..desktopMaxBulkSectors sectors directly
/// into a caller-owned contiguous shared BufH grant with 0 desktopStageCopy and
/// 0 4 KB exchange-frame chunking. Returns 0 on success, 1 on failure.
let desktopBulkRead (env: DesktopEnvironment) (sharedBuf: BufH) (lba: int64) (sectors: int) : int =
    desktopDiskReset env
    match env.BulkDisk with
    | Some bulk when sectors >= 1 && sectors <= desktopMaxBulkSectors &&
                     lba >= 0L && lba <= bulk.BulkCapacity - int64 sectors &&
                     desktopSharedBufValid sharedBuf sectors ->
        if bulk.BulkRead lba sectors sharedBuf then 0 else 1
    | _ -> 1

/// Zero-copy bulk disk write: transfers 1..desktopMaxBulkSectors sectors directly
/// from a caller-owned contiguous shared BufH grant with 0 desktopStageCopy and
/// 0 4 KB exchange-frame chunking. Returns 0 on success, 1 on failure.
let desktopBulkWrite (env: DesktopEnvironment) (sharedBuf: BufH) (lba: int64) (sectors: int) : int =
    desktopDiskReset env
    match env.BulkDisk with
    | Some bulk when sectors >= 1 && sectors <= desktopMaxBulkSectors &&
                     lba >= 0L && lba <= bulk.BulkCapacity - int64 sectors &&
                     desktopSharedBufValid sharedBuf sectors ->
        if bulk.BulkWrite lba sectors sharedBuf then 0 else 1
    | _ -> 1

/// Zero-copy bulk installation read: transfers 1..64 installation sectors directly
/// into a caller-owned contiguous shared BufH grant in ONE provider request with
/// 0 desktopStageCopy calls (eliminating 8x 4 KB exchange-frame chunk copies).
/// Returns 0 on success, 1 on failure.
let desktopInstallBulkRead (env: DesktopEnvironment) (sharedBuf: BufH) (lba: int64) (sectors: int) : int =
    desktopDiskReset env
    match env.Install with
    | Some media when sectors >= 1 && sectors <= desktopWindowSectors &&
                      lba >= 0L && lba <= media.InstallCapacity - int64 sectors &&
                      desktopSharedBufValid sharedBuf sectors &&
                      media.InstallLive () ->
        if media.InstallRead lba sectors sharedBuf && media.InstallLive () then 0 else 1
    | _ -> 1

// Zero-copy bulk disk pipe opcodes (batched multi-sector shared-window grants).
let desktopPipeOpRead = 1
let desktopPipeOpWrite = 2
let desktopPipeOpInstallRead = 3
let desktopPipeOpFlush = 4

type DesktopDiskPipeSlot = {
    mutable Op: int
    mutable Lba: int64
    mutable Sectors: int
    mutable SharedBuf: BufH
    mutable Cookie: int64
    mutable Status: int
}

/// Fixed-capacity batched zero-copy bulk disk pipe over caller-owned shared BufH
/// grants (Rbt.Pipe / single-doorbell batch pattern). Zero heap allocation on
/// enqueue/drain and zero desktopStageCopy / 4 KB exchange-page chunking.
type DesktopDiskPipe = {
    Slots: DesktopDiskPipeSlot[]
    mutable Submitted: int
    mutable Completed: int
    mutable BulkOpsCompleted: int64
    mutable BulkSectorsMoved: int64
    mutable ZeroCopyTransfers: int64
}

let desktopDiskPipeCreate (capacity: int) : DesktopDiskPipe =
    let cap = if capacity < 1 then 1 elif capacity > 64 then 64 else capacity
    let slots =
        Array.init cap (fun _ ->
            { Op = 0; Lba = 0L; Sectors = 0; SharedBuf = 0<bufh>; Cookie = 0L; Status = 0 })
    { Slots = slots; Submitted = 0; Completed = 0
      BulkOpsCompleted = 0L; BulkSectorsMoved = 0L; ZeroCopyTransfers = 0L }

let desktopDiskPipeEnqueue
    (pipe: DesktopDiskPipe)
    (op: int)
    (lba: int64)
    (sectors: int)
    (sharedBuf: BufH)
    (cookie: int64)
    : bool =
    if pipe.Submitted >= pipe.Slots.Length then false
    else
        let slot = pipe.Slots.[pipe.Submitted]
        slot.Op <- op
        slot.Lba <- lba
        slot.Sectors <- sectors
        slot.SharedBuf <- sharedBuf
        slot.Cookie <- cookie
        slot.Status <- 1
        pipe.Submitted <- pipe.Submitted + 1
        true

/// Drain all queued zero-copy bulk transfers in one batch without 4 KB chunking.
/// Returns the number of completed slots.
let desktopDiskPipeDrain (env: DesktopEnvironment) (pipe: DesktopDiskPipe) : int =
    let count = pipe.Submitted
    for i = 0 to count - 1 do
        let s = pipe.Slots.[i]
        let st =
            if s.Op = desktopPipeOpRead then
                desktopBulkRead env s.SharedBuf s.Lba s.Sectors
            elif s.Op = desktopPipeOpWrite then
                desktopBulkWrite env s.SharedBuf s.Lba s.Sectors
            elif s.Op = desktopPipeOpInstallRead then
                desktopInstallBulkRead env s.SharedBuf s.Lba s.Sectors
            elif s.Op = desktopPipeOpFlush then
                match env.BulkDisk with
                | Some bulk -> if bulk.BulkFlush () then 0 else 1
                | None ->
                    match env.Disk with
                    | Some disk -> if disk.Flush () then 0 else 1
                    | None -> 1
            else 1
        s.Status <- st
        if st = 0 then
            pipe.BulkOpsCompleted <- pipe.BulkOpsCompleted + 1L
            if s.Op <> desktopPipeOpFlush then
                pipe.BulkSectorsMoved <- pipe.BulkSectorsMoved + int64 s.Sectors
                pipe.ZeroCopyTransfers <- pipe.ZeroCopyTransfers + 1L
    pipe.Completed <- count
    pipe.Submitted <- 0
    count

/// Total 512-byte sectors on the read-only G: installation volume, or 0 if absent.
let desktopInstallCapacity (env: DesktopEnvironment) : int64 =
    match env.Install with
    | Some media -> media.InstallCapacity
    | None -> 0L

/// Read `count` 512-byte sectors starting at `lba` from the read-only G: installation
/// volume directly into kernel memory `dst` (using `env.Stage` in chunks).
let desktopInstallReadDirect (env: DesktopEnvironment) (lba: int64) (count: int) (dst: KPtr) : bool =
    match env.Install with
    | Some media when not (kIsNull env.Buffer) && env.StageSectors > 0 && count > 0 &&
                      lba >= 0L && lba <= media.InstallCapacity - int64 count ->
        desktopDiskReset env
        let mutable doneSec = 0
        let mutable ok = true
        while ok && doneSec < count do
            let chunk = min (count - doneSec) env.StageSectors
            if media.InstallRead (lba + int64 doneSec) chunk env.Stage && media.InstallLive () then
                kCopy (kAdd dst (doneSec * HV_DISK_SECTOR)) env.Buffer (chunk * HV_DISK_SECTOR)
                doneSec <- doneSec + chunk
            else
                ok <- false
        ok
    | _ -> false

// Whether windows can be offered: only on a whole-window stage, and only from
// a provider whose identity can be checked again before each later copy.
let private desktopWindowReady (env: DesktopEnvironment) (media: DesktopInstall) : bool =
    not (kIsNull env.Buffer) && env.StageSectors >= desktopWindowSectors && media.InstallLive ()

// Read 1..8 installation sectors into the exchange frame with one request.
// All three requests below fetch the shared LBA once, before data replaces it.
let private desktopInstallRead (env: DesktopEnvironment) (media: DesktopInstall)
                               (exchange: KPtr) (count: int) : int =
    let first = int64 (kRd32 exchange 0<bytes>)
    if count > env.StageSectors ||
       not (NtVfsBridge.installRangeOk media.InstallCapacity first count) ||
       not (media.InstallRead first count env.Stage) then 1
    else
        desktopStageCopy env exchange 0 count
        0

// Read a window of exactly total sectors and hand out its first page.
let private desktopWindowStart (env: DesktopEnvironment) (media: DesktopInstall)
                               (exchange: KPtr) (total: int) : int =
    let first = int64 (kRd32 exchange 0<bytes>)
    if total <= desktopPageSectors || total > desktopWindowSectors ||
       first < 0L || first > media.InstallCapacity - int64 total ||
       not (desktopWindowReady env media) ||
       not (media.InstallRead first total env.Stage) ||
       // The provider may have been revoked during the read.
       not (media.InstallLive ()) then 1
    else
        desktopStageCopy env exchange 0 desktopPageSectors
        media.WindowStage <- env.Stage
        media.WindowNext <- first + int64 desktopPageSectors
        media.WindowAt <- desktopPageSectors
        media.WindowLeft <- total - desktopPageSectors
        0

// Hand out the next page of the window. The window is dropped first, and only
// a success that leaves sectors over puts the rest back.
let private desktopWindowContinue (env: DesktopEnvironment) (media: DesktopInstall)
                                  (exchange: KPtr) (remaining: int) : int =
    let first = int64 (kRd32 exchange 0<bytes>)
    let stage = media.WindowStage
    let next = media.WindowNext
    let at = media.WindowAt
    let left = media.WindowLeft
    desktopWindowDrop media
    if remaining < 1 || remaining > desktopWindowSectors - desktopPageSectors ||
       remaining <> left || first <> next || stage <> env.Stage ||
       not (desktopWindowReady env media) then 1
    else
        let count = if left < desktopPageSectors then left else desktopPageSectors
        desktopStageCopy env exchange at count
        if left > count then
            media.WindowStage <- stage
            media.WindowNext <- next + int64 count
            media.WindowAt <- at + count
            media.WindowLeft <- left - count
        0

// The top two payload bits select a short read, a continuation or a start.
// Anything but a continuation ends the current window.
let private desktopInstallRequest (env: DesktopEnvironment) (media: DesktopInstall)
                                  (exchange: KPtr) (payload: int) : int =
    let kind = payload >>> 18
    if kind = 1 then desktopWindowContinue env media exchange (payload &&& 0x3ffff)
    else
        desktopWindowDrop media
        if kind = 2 then desktopWindowStart env media exchange (payload &&& 0x3ffff)
        else
            let count = NtVfsBridge.installCount payload
            if count > 0 then desktopInstallRead env media exchange count else 1

// Read one legacy sector into the exchange frame. The caller checks the range.
let private desktopLegacyRead (env: DesktopEnvironment) (media: DesktopLegacy)
                              (exchange: KPtr) (lba: int) : int =
    if media.LegacyRead (int64 lba) env.Stage then
        if exchange <> env.Buffer then
            kCopy exchange env.Buffer HV_DISK_SECTOR
        0
    else 1

// Private media, in the 0x3d namespace only:
//   0x3d500000 | (count - 1): read 1..8 installation sectors; the exchange
//                             frame holds the u32 LBA, then the data
//   0x3d580000 | total: read a window of 9..64 installation sectors at that
//                       LBA; the frame then holds the first 8
//   0x3d540000 | remaining: the next min(8, remaining) sectors of the window;
//                           the frame holds their LBA, then the data. Both
//                           must be exactly what the window has left (1..56)
//   0x3d600000 | lba: read one legacy profile sector
//   0x3d700000 | lba, 0x3d800000: obsolete profile write, flush; always fail
//   0x3d900000, 0x3d900001: installation, profile capacity (0 if absent)
//   0x3d900040: the largest window, 64, or 0 if windows are not offered
// I/O returns 0 on success or 1 on failure. A failure leaves the frame alone.
// Any other disk, hive or media request, valid or not, ends the window, as
// does a failed continuation. Its data is never handed out twice.
let private desktopMediaRequest (env: DesktopEnvironment) (exchange: KPtr)
                                (selector: int) (payload: int) : int =
    match selector with
    | 5 ->
        match env.Install with
        | Some media when not (kIsNull env.Buffer) -> desktopInstallRequest env media exchange payload
        | _ ->
            desktopDiskReset env
            1
    | 6 ->
        match env.Profile with
        | Some media when NtVfsBridge.profileLbaOk media.LegacyCapacity payload && not (kIsNull env.Buffer) ->
            desktopLegacyRead env media exchange payload
        | _ -> 1
    | 9 ->
        match payload with
        | 0 ->
            match env.Install with
            | Some media -> int media.InstallCapacity
            | None -> 0
        | 1 ->
            match env.Profile with
            | Some media -> int media.LegacyCapacity
            | None -> 0
        | 0x40 ->
            match env.Install with
            | Some media when desktopWindowReady env media -> desktopWindowSectors
            | _ -> 0
        | _ -> 0
    | _ -> 1

// The answer in a namespace without a usable provider.
let private desktopNoProvider (selector: int) (payload: int) : int =
    if (selector = 0 && payload = 0) || selector = 4 then 0 else 1

// Legacy hive, in the 0x37 namespace: the disk selectors below, less write
// and flush. Those always fail, and the descriptor offers neither: its
// operation bitmask is capacity and read, and fields 6 and 7 are zero.
let private desktopHiveRequest (env: DesktopEnvironment) (exchange: KPtr)
                               (selector: int) (payload: int) : int =
    match env.Hive with
    | Some media when media.LegacyCapacity > 0L && media.LegacyCapacity <= 0x100000L ->
        match selector with
        | 0 when payload = 0 -> int media.LegacyCapacity
        | 1 when int64 payload < media.LegacyCapacity && not (kIsNull env.Buffer) ->
            desktopLegacyRead env media exchange payload
        | 4 ->
            match payload with
            | 0 -> 1
            | 1 -> int HV_DISK_SECTOR
            | 2 -> int media.LegacyCapacity
            | 3 -> 0x3
            | 4 | 5 -> payload - 4
            | _ -> 0
        | _ -> 1
    | _ -> desktopNoProvider selector payload

// NT wire: 0x3d400000 | (slot << 8) | field (8 bits each). Slot 0 is
// disk; other slots/fields return zero. Read field 0 first: 0 is absent,
// 1 is the 512-byte sector interface, revision 1. For a present slot:
//   1 = sector bytes, 2 = total sectors, 3 = supported operation bitmask;
//   4..7 = selectors for capacity, read, write, flush, respectively.
// Cache selectors on the NT device for this connection only. Invoke with
// 0x3d000000 | (selector << 20) | lba. Capacity and flush require LBA 0.
// Capacity returns the sector count (0 if absent); I/O returns 0 on success
// or 1 on failure. Read/write use bytes [0,512) of the caller's exchange
// frame; a successful read replaces them, a write takes them as input.
let desktopDiskRequest (env: DesktopEnvironment) (exchange: KPtr) (word: int) : int =
    let selector = (word >>> 20) &&& 15
    let payload = word &&& 0xfffff
    // Every other request may reuse the stage, so it ends any installation
    // window. Installation reads decide that for themselves.
    if not (NtVfsBridge.isMediaWord word && selector = 5) then desktopDiskReset env
    // A word outside every namespace gets no provider, never the host disk.
    let provider = if NtVfsBridge.isDiskWord word then env.Disk else None
    // Do not advertise a provider whose full capacity cannot be addressed.
    match provider with
    | _ when NtVfsBridge.isMediaWord word -> desktopMediaRequest env exchange selector payload
    | _ when NtVfsBridge.isHiveWord word -> desktopHiveRequest env exchange selector payload
    | Some disk when disk.Capacity > 0L && disk.Capacity <= 0x100000L ->
        match selector with
        | 0 when payload = 0 -> int disk.Capacity
        | 1 | 2 when int64 payload < disk.Capacity && not (kIsNull env.Buffer) ->
            if selector = 1 then
                if disk.ReadSector (int64 payload) env.Stage then
                    if exchange <> env.Buffer then
                        kCopy exchange env.Buffer HV_DISK_SECTOR
                    0
                else 1
            else
                if exchange <> env.Buffer then
                    kCopy env.Buffer exchange HV_DISK_SECTOR
                if disk.WriteSector (int64 payload) env.Stage then 0 else 1
        | 3 when payload = 0 -> if disk.Flush () then 0 else 1
        | 4 ->
            match payload with
            | 0 -> 1
            | 1 -> int HV_DISK_SECTOR
            | 2 -> int disk.Capacity
            | 3 -> 0xf
            | 4 | 5 | 6 | 7 -> payload - 4
            | _ -> 0
        | _ -> 1
    | _ -> desktopNoProvider selector payload
