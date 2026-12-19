[<AutoOpen>]
module NtServices

type DesktopF12 = Released | GuestKey | RestartKey

type DesktopScreen = {
    Client: RawSurface.Client
    mutable F12: DesktopF12
    mutable Restart: bool
}

let desktopScreen client = { Client = client; F12 = Released; Restart = false }

// Bind F12 on the first make, not on repeats or break: PS/2 repeats are
// another make and the user can release the modifier first. Only a complete
// plain press in one focused desktop requests its graceful close and restart.
let desktopPoll (display: DesktopScreen) =
    let input = RawSurface.poll display.Client
    match input.Scalar with
    | 0x01010058 | 0x01020058 ->
        if input.Scalar = 0x01010058 && display.F12 = Released then
            display.F12 <- if input.Mods = 0 then RestartKey else GuestKey
        if display.F12 = GuestKey then input.Scalar else 0
    | 0x01000058 ->
        let owner = display.F12
        display.F12 <- Released
        match owner with
        | GuestKey -> input.Scalar
        | Released -> 0
        | RestartKey ->
            display.Restart <- true
            0x06000000
    | 0x05000000 ->
        display.F12 <- Released
        input.Scalar
    | _ -> input.Scalar

type DesktopDisk = {
    Capacity: int64
    ReadSector: int64 -> BufH -> bool
    WriteSector: int64 -> BufH -> bool
    Flush: unit -> bool
}

type DesktopEnvironment = private {
    Disk: DesktopDisk option
    Hive: DesktopDisk option
    Stage: BufH
    Buffer: KPtr
}

let desktopEnvironment disk hive : DesktopEnvironment =
    { Disk = disk; Hive = hive; Stage = 0<bufh>; Buffer = kptrNull }

let desktopBlockSlice port first count =
    if first < 0L || count <= 0L || count > hvDiskCapacity port - first then None
    else
        let transfer op lba stage =
            lba >= 0L && lba < count && hvDiskIo port op (first + lba) 1 (bufRaw stage)
        Some { Capacity = count
               ReadSector = transfer HV_DISK_READ
               WriteSector = transfer HV_DISK_WRITE
               Flush = fun () -> hvDiskIo port HV_DISK_FLUSH 0L 0 0 }

// The bound caller owns and retains this contiguous sector staging buffer.
// Only its grant, never the NT exchange frame, goes to the disk provider.
let desktopDiskBind (env: DesktopEnvironment) (stage: int) : DesktopEnvironment =
    let handle = bufH stage
    { env with Stage = handle; Buffer = bufAddrK handle }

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
    let hive = word >>> 24 = 0x37
    let selector = (word >>> 20) &&& 15
    let payload = word &&& 0xfffff
    // Do not advertise a provider whose full capacity cannot be addressed.
    match (if hive then env.Hive else env.Disk) with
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
    | _ -> if (selector = 0 && payload = 0) || selector = 4 then 0 else 1
