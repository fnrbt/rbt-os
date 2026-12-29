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

// Installation media keeps only its read capability; there is no write or
// flush here for a request to reach.
type DesktopInstall = private {
    InstallCapacity: int64
    InstallRead: int64 -> BufH -> bool
}

// The legacy hive and profile slices exist only to be migrated from. Like the
// installation they keep no write or flush; writable storage is CowFs.
type DesktopLegacy = private {
    LegacyCapacity: int64
    LegacyRead: int64 -> BufH -> bool
}

type DesktopEnvironment = private {
    Disk: DesktopDisk option
    Hive: DesktopLegacy option
    Profile: DesktopLegacy option
    Install: DesktopInstall option
    Vfs: NtVfsBridge.NtVfsSession option
    Stage: BufH
    Buffer: KPtr
}

let private desktopLegacy (disk: DesktopDisk) : DesktopLegacy =
    { LegacyCapacity = disk.Capacity; LegacyRead = disk.ReadSector }

/// The hive's write and flush are dropped here; only the disk stays writable.
let desktopEnvironment (disk: DesktopDisk option) (hive: DesktopDisk option) : DesktopEnvironment =
    let legacy =
        match hive with
        | Some source -> Some (desktopLegacy source)
        | None -> None
    { Disk = disk; Hive = legacy; Profile = None; Install = None
      Vfs = None; Stage = 0<bufh>; Buffer = kptrNull }

/// Attach the optional private media. A slice outside its size limit is
/// treated as absent. Both slices lose their write and flush here.
let desktopAttachMedia (env: DesktopEnvironment) (profile: DesktopDisk option)
                       (install: DesktopDisk option) : DesktopEnvironment =
    let legacy =
        match profile with
        | Some disk when NtVfsBridge.profileCapacityOk disk.Capacity -> Some (desktopLegacy disk)
        | _ -> None
    let readable =
        match install with
        | Some disk when NtVfsBridge.installCapacityOk disk.Capacity ->
            Some { InstallCapacity = disk.Capacity; InstallRead = disk.ReadSector }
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

// Adapt 4 KiB block callbacks (e.g. a BlockLease grant) to a 512-byte DesktopDisk.
let desktopDiskFromBlocks
    (blockCount: int64)
    (read4k: int64 -> byte[] -> int -> bool)
    (write4k: int64 -> byte[] -> int -> bool)
    (flush: unit -> bool)
    : DesktopDisk =
    let sectorDisk = NtVfsBridge.diskFromBlockOps blockCount read4k write4k flush
    let scratch = Array.zeroCreate<byte> NtVfsBridge.ntSectorBytes
    let readSector lba (stage: BufH) =
        let raw = bufRaw stage
        let dst = bufAddrK stage
        if raw = 0 || kIsNull dst || bufIsContig raw <> 1 || bufLen raw < NtVfsBridge.ntSectorBytes then false
        elif not (sectorDisk.ReadSector lba scratch 0) then false
        else
            for i = 0 to NtVfsBridge.ntSectorBytes - 1 do
                kWr8 dst (i * 1<bytes>) (int scratch.[i])
            true
    let writeSector lba (stage: BufH) =
        let raw = bufRaw stage
        let src = bufAddrK stage
        if raw = 0 || kIsNull src || bufIsContig raw <> 1 || bufLen raw < NtVfsBridge.ntSectorBytes then false
        else
            for i = 0 to NtVfsBridge.ntSectorBytes - 1 do
                scratch.[i] <- byte (kRd8 src (i * 1<bytes>))
            sectorDisk.WriteSector lba scratch 0
    { Capacity = sectorDisk.SectorCount
      ReadSector = readSector
      WriteSector = writeSector
      Flush = sectorDisk.Flush }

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

// The bound caller owns and retains this contiguous sector staging buffer.
// Only its grant, never the NT exchange frame, goes to the disk provider.
let desktopDiskBind (env: DesktopEnvironment) (stage: int) : DesktopEnvironment =
    let handle = bufH stage
    { env with Stage = handle; Buffer = bufAddrK handle }

// Read contiguous installation sectors into the one-page exchange frame.
// Fetch the shared LBA once, before the first sector overwrites it.
let private desktopInstallRead (env: DesktopEnvironment) (media: DesktopInstall)
                               (exchange: KPtr) (count: int) : int =
    let first = int64 (kRd32 exchange 0<bytes>)
    if not (NtVfsBridge.installRangeOk media.InstallCapacity first count) then 1
    else
        let mutable i = 0
        while i < count && media.InstallRead (first + int64 i) env.Stage do
            kCopy (kAdd exchange (i * 512<bytes>)) env.Buffer HV_DISK_SECTOR
            i <- i + 1
        if i = count then 0 else 1

// Read one legacy sector into the exchange frame. The caller checks the range.
let private desktopLegacyRead (env: DesktopEnvironment) (media: DesktopLegacy)
                              (exchange: KPtr) (lba: int) : int =
    if media.LegacyRead (int64 lba) env.Stage then
        kCopy exchange env.Buffer HV_DISK_SECTOR
        0
    else 1

// Private media, in the 0x3d namespace only:
//   0x3d500000 | (count - 1): read 1..8 installation sectors; the exchange
//                             frame holds the u32 LBA, then the data
//   0x3d600000 | lba: read one legacy profile sector
//   0x3d700000 | lba, 0x3d800000: obsolete profile write, flush; always fail
//   0x3d900000, 0x3d900001: installation, profile capacity (0 if absent)
// I/O returns 0 on success or 1 on failure.
let private desktopMediaRequest (env: DesktopEnvironment) (exchange: KPtr)
                                (selector: int) (payload: int) : int =
    match selector with
    | 5 ->
        match env.Install with
        | Some media when NtVfsBridge.installCount payload > 0 && not (kIsNull env.Buffer) ->
            desktopInstallRead env media exchange (NtVfsBridge.installCount payload)
        | _ -> 1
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
                    kCopy exchange env.Buffer HV_DISK_SECTOR
                    0
                else 1
            else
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
