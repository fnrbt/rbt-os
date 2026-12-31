module VmAppleCfg

// ============================================================================
// Phase 2.2: Pure-F# vmapple-cfg MMIO Platform Configuration & NVRAM Device.
//
// Exposes Apple Silicon virtual machine identity and persistent NVRAM to
// AVPBooter / iBoot / XNU via typed F# DU register decoding:
//   - Protocol version, CPU count, platform version
//   - 64-bit ECID, board-id, chip-id, mac-mode flags, RAM size
//   - Hardware model, serial number, SoC name, 128-bit machine UUID, boot-args
//   - Guest-writable runtime handoff flags (AVPBooter -> XNU stage tracking)
//   - Indexed & direct-window NVRAM store + Apple key=value\0 helpers
//
// Obeys os/ARCHITECTURE.md strictly:
//   - Idiomatic F# DUs & records, ZERO [<NoAlloc>], ZERO mutable globals.
//   - Explicit NVRAM sync callback; zero ambient authority.
// ============================================================================

// ---- Constants & Flags -----------------------------------------------------

[<Literal>]
let CFG_VERSION = 2u

[<Literal>]
let MAC_MODE_ENABLED = 0x00000001u
[<Literal>]
let MAC_MODE_SECURE_BOOT = 0x00000002u
[<Literal>]
let MAC_MODE_SIP_DISABLED = 0x00000004u
[<Literal>]
let MAC_MODE_AMFI_ALLOW = 0x00000008u
[<Literal>]
let MAC_MODE_RECOVERY = 0x00000010u
[<Literal>]
let MAC_MODE_VERBOSE = 0x00000020u

[<Literal>]
let STATUS_READY = 0x00000001u
[<Literal>]
let STATUS_NVRAM_DIRTY = 0x00000002u

[<Literal>]
let CMD_NVRAM_SYNC = 1u
[<Literal>]
let CMD_NVRAM_CLEAR = 2u
[<Literal>]
let CMD_RESET_RUN_FLAGS = 3u

// MMIO register layout offsets
[<Literal>]
let OFF_VERSION = 0x000
[<Literal>]
let OFF_NR_CPUS = 0x004
[<Literal>]
let OFF_PLATFORM_VER = 0x008
[<Literal>]
let OFF_ECID_LO = 0x010
[<Literal>]
let OFF_ECID_HI = 0x014
[<Literal>]
let OFF_BOARD_ID = 0x018
[<Literal>]
let OFF_CHIP_ID = 0x01C
[<Literal>]
let OFF_MAC_MODE = 0x020
[<Literal>]
let OFF_RAM_SIZE_LO = 0x028
[<Literal>]
let OFF_RAM_SIZE_HI = 0x02C
[<Literal>]
let OFF_RUN_FLAGS = 0x030
[<Literal>]
let OFF_STATUS = 0x034
[<Literal>]
let OFF_COMMAND = 0x038
[<Literal>]
let OFF_HW_MODEL = 0x040       // 32 bytes (0x040..0x05F)
[<Literal>]
let OFF_SERIAL = 0x060         // 32 bytes (0x060..0x07F)
[<Literal>]
let OFF_SOC_NAME = 0x080       // 32 bytes (0x080..0x09F)
[<Literal>]
let OFF_MACHINE_UUID = 0x0A0   // 16 bytes (0x0A0..0x0AF)
[<Literal>]
let OFF_BOOT_ARGS = 0x100      // 256 bytes (0x100..0x1FF)
[<Literal>]
let OFF_NVRAM_SIZE = 0x200
[<Literal>]
let OFF_NVRAM_CURSOR = 0x204
[<Literal>]
let OFF_NVRAM_DATA = 0x208
[<Literal>]
let OFF_NVRAM_WINDOW = 0x400   // 3072 bytes direct window (0x400..0xFFF)
[<Literal>]
let NVRAM_WINDOW_BYTES = 0xC00

// ---- Typed Register & Command DUs ------------------------------------------

type CfgReg =
    | RegVersion
    | RegNrCpus
    | RegPlatformVer
    | RegEcidLo
    | RegEcidHi
    | RegBoardId
    | RegChipId
    | RegMacMode
    | RegRamSizeLo
    | RegRamSizeHi
    | RegRunFlags
    | RegStatus
    | RegCommand
    | RegHwModelByte of offset: int
    | RegSerialByte of offset: int
    | RegSocNameByte of offset: int
    | RegUuidByte of offset: int
    | RegBootArgsByte of offset: int
    | RegNvramSize
    | RegNvramCursor
    | RegNvramData
    | RegNvramWindow of offset: int
    | RegUnknown of offset: int

type CfgCommand =
    | CmdNvramSync
    | CmdNvramClear
    | CmdResetRunFlags
    | CmdUnknown of uint32

type CfgInit =
    { NrCpus: uint32
      PlatformVer: uint32
      Ecid: uint64
      BoardId: uint32
      ChipId: uint32
      MacMode: uint32
      RamSize: uint64
      HwModel: string
      Serial: string
      SocName: string
      MachineUuid: byte[]
      BootArgs: string
      NvramBytes: int
      OnNvramSync: (byte[] -> unit) option }

type State =
    { Version: uint32
      NrCpus: uint32
      PlatformVer: uint32
      Ecid: uint64
      BoardId: uint32
      ChipId: uint32
      mutable MacMode: uint32
      RamSize: uint64
      mutable RunFlags: uint32
      mutable NvramDirty: bool
      HwModelBuf: byte[]
      SerialBuf: byte[]
      SocNameBuf: byte[]
      UuidBuf: byte[]
      BootArgsBuf: byte[]
      Nvram: byte[]
      mutable NvramCursor: int
      mutable NvramSyncCount: int64
      OnNvramSync: (byte[] -> unit) option }

let private copyAsciiFixed (dst: byte[]) (s: string) : unit =
    let mutable i = 0
    let limit = if s.Length < dst.Length - 1 then s.Length else dst.Length - 1
    while i < limit do
        dst.[i] <- byte s.[i]
        i <- i + 1
    while i < dst.Length do
        dst.[i] <- 0uy
        i <- i + 1

let private readFixedBytes (buf: byte[]) (off: int) (size: int) : uint64 =
    let mutable v = 0UL
    let mutable i = 0
    while i < size do
        let idx = off + i
        let b = if idx >= 0 && idx < buf.Length then uint64 buf.[idx] else 0UL
        v <- v ||| (b <<< (i * 8))
        i <- i + 1
    v

let private writeFixedBytes (buf: byte[]) (off: int) (size: int) (value: uint64) : unit =
    let mutable i = 0
    while i < size do
        let idx = off + i
        if idx >= 0 && idx < buf.Length then
            buf.[idx] <- byte ((value >>> (i * 8)) &&& 0xFFUL)
        i <- i + 1

let defaultInit () : CfgInit =
    { NrCpus = 4u
      PlatformVer = 1u
      Ecid = 0x0011223344556677UL
      BoardId = 0x90u
      ChipId = 0xFE00u
      MacMode = MAC_MODE_ENABLED ||| MAC_MODE_VERBOSE
      RamSize = 0x100000000UL
      HwModel = "VirtualMac2,1"
      Serial = "RBT0VMAPPLE01"
      SocName = "Apple M1 (Virtual)"
      MachineUuid = [| 0x52uy; 0x42uy; 0x54uy; 0x4Fuy; 0x53uy; 0x4Duy; 0x41uy; 0x43uy
                       0x80uy; 0x01uy; 0x12uy; 0x34uy; 0x56uy; 0x78uy; 0x9Auy; 0xBCuy |]
      BootArgs = "serial=3 debug=0x14e -v"
      NvramBytes = 4096
      OnNvramSync = None }

let create (init: CfgInit) : State =
    let hw = Array.zeroCreate<byte> 32
    let ser = Array.zeroCreate<byte> 32
    let soc = Array.zeroCreate<byte> 32
    let uuid = Array.zeroCreate<byte> 16
    let bargs = Array.zeroCreate<byte> 256
    copyAsciiFixed hw init.HwModel
    copyAsciiFixed ser init.Serial
    copyAsciiFixed soc init.SocName
    copyAsciiFixed bargs init.BootArgs
    let uLen = if init.MachineUuid.Length < 16 then init.MachineUuid.Length else 16
    let mutable i = 0
    while i < uLen do
        uuid.[i] <- init.MachineUuid.[i]
        i <- i + 1
    let nvCap = if init.NvramBytes < 256 then 256 elif init.NvramBytes > 65536 then 65536 else init.NvramBytes
    { Version = CFG_VERSION
      NrCpus = init.NrCpus
      PlatformVer = init.PlatformVer
      Ecid = init.Ecid
      BoardId = init.BoardId
      ChipId = init.ChipId
      MacMode = init.MacMode
      RamSize = init.RamSize
      RunFlags = 0u
      NvramDirty = false
      HwModelBuf = hw
      SerialBuf = ser
      SocNameBuf = soc
      UuidBuf = uuid
      BootArgsBuf = bargs
      Nvram = Array.zeroCreate<byte> nvCap
      NvramCursor = 0
      NvramSyncCount = 0L
      OnNvramSync = init.OnNvramSync }

/// Decode an MMIO byte offset into a strongly typed CfgReg DU.
let decodeReg (off: int) : CfgReg =
    if off = OFF_VERSION then RegVersion
    elif off = OFF_NR_CPUS then RegNrCpus
    elif off = OFF_PLATFORM_VER then RegPlatformVer
    elif off = OFF_ECID_LO then RegEcidLo
    elif off = OFF_ECID_HI then RegEcidHi
    elif off = OFF_BOARD_ID then RegBoardId
    elif off = OFF_CHIP_ID then RegChipId
    elif off = OFF_MAC_MODE then RegMacMode
    elif off = OFF_RAM_SIZE_LO then RegRamSizeLo
    elif off = OFF_RAM_SIZE_HI then RegRamSizeHi
    elif off = OFF_RUN_FLAGS then RegRunFlags
    elif off = OFF_STATUS then RegStatus
    elif off = OFF_COMMAND then RegCommand
    elif off >= OFF_HW_MODEL && off < OFF_HW_MODEL + 32 then RegHwModelByte (off - OFF_HW_MODEL)
    elif off >= OFF_SERIAL && off < OFF_SERIAL + 32 then RegSerialByte (off - OFF_SERIAL)
    elif off >= OFF_SOC_NAME && off < OFF_SOC_NAME + 32 then RegSocNameByte (off - OFF_SOC_NAME)
    elif off >= OFF_MACHINE_UUID && off < OFF_MACHINE_UUID + 16 then RegUuidByte (off - OFF_MACHINE_UUID)
    elif off >= OFF_BOOT_ARGS && off < OFF_BOOT_ARGS + 256 then RegBootArgsByte (off - OFF_BOOT_ARGS)
    elif off = OFF_NVRAM_SIZE then RegNvramSize
    elif off = OFF_NVRAM_CURSOR then RegNvramCursor
    elif off = OFF_NVRAM_DATA then RegNvramData
    elif off >= OFF_NVRAM_WINDOW && off < OFF_NVRAM_WINDOW + NVRAM_WINDOW_BYTES then RegNvramWindow (off - OFF_NVRAM_WINDOW)
    else RegUnknown off

let decodeCommand (v: uint32) : CfgCommand =
    if v = CMD_NVRAM_SYNC then CmdNvramSync
    elif v = CMD_NVRAM_CLEAR then CmdNvramClear
    elif v = CMD_RESET_RUN_FLAGS then CmdResetRunFlags
    else CmdUnknown v

let mmioRead (st: State) (off: int) (size: int) : uint64 =
    let sz = if size < 1 then 1 elif size > 8 then 8 else size
    match decodeReg off with
    | RegVersion -> uint64 st.Version
    | RegNrCpus -> uint64 st.NrCpus
    | RegPlatformVer -> uint64 st.PlatformVer
    | RegEcidLo -> if sz = 8 then st.Ecid else st.Ecid &&& 0xFFFFFFFFUL
    | RegEcidHi -> st.Ecid >>> 32
    | RegBoardId -> uint64 st.BoardId
    | RegChipId -> uint64 st.ChipId
    | RegMacMode -> uint64 st.MacMode
    | RegRamSizeLo -> if sz = 8 then st.RamSize else st.RamSize &&& 0xFFFFFFFFUL
    | RegRamSizeHi -> st.RamSize >>> 32
    | RegRunFlags -> uint64 st.RunFlags
    | RegStatus -> uint64 (STATUS_READY ||| (if st.NvramDirty then STATUS_NVRAM_DIRTY else 0u))
    | RegCommand -> 0UL
    | RegHwModelByte o -> readFixedBytes st.HwModelBuf o sz
    | RegSerialByte o -> readFixedBytes st.SerialBuf o sz
    | RegSocNameByte o -> readFixedBytes st.SocNameBuf o sz
    | RegUuidByte o -> readFixedBytes st.UuidBuf o sz
    | RegBootArgsByte o -> readFixedBytes st.BootArgsBuf o sz
    | RegNvramSize -> uint64 st.Nvram.Length
    | RegNvramCursor -> uint64 st.NvramCursor
    | RegNvramData ->
        let v = readFixedBytes st.Nvram st.NvramCursor sz
        let next = st.NvramCursor + sz
        st.NvramCursor <- if next >= st.Nvram.Length then 0 else next
        v
    | RegNvramWindow o -> readFixedBytes st.Nvram o sz
    | RegUnknown _ -> 0UL

let mmioWrite (st: State) (off: int) (size: int) (value: uint64) : unit =
    let sz = if size < 1 then 1 elif size > 8 then 8 else size
    let v32 = uint32 (value &&& 0xFFFFFFFFUL)
    match decodeReg off with
    | RegMacMode -> st.MacMode <- v32
    | RegRunFlags -> st.RunFlags <- v32
    | RegCommand ->
        match decodeCommand v32 with
        | CmdNvramSync ->
            st.NvramDirty <- false
            st.NvramSyncCount <- st.NvramSyncCount + 1L
            match st.OnNvramSync with
            | Some cb ->
                let snap = Array.zeroCreate<byte> st.Nvram.Length
                let mutable i = 0
                while i < st.Nvram.Length do
                    snap.[i] <- st.Nvram.[i]
                    i <- i + 1
                cb snap
            | None -> ()
        | CmdNvramClear ->
            let mutable i = 0
            while i < st.Nvram.Length do
                st.Nvram.[i] <- 0uy
                i <- i + 1
            st.NvramCursor <- 0
            st.NvramDirty <- true
        | CmdResetRunFlags ->
            st.RunFlags <- 0u
        | CmdUnknown _ -> ()
    | RegBootArgsByte o -> writeFixedBytes st.BootArgsBuf o sz value
    | RegNvramCursor ->
        let c = int v32
        if c >= 0 && c < st.Nvram.Length then st.NvramCursor <- c
    | RegNvramData ->
        writeFixedBytes st.Nvram st.NvramCursor sz value
        let next = st.NvramCursor + sz
        st.NvramCursor <- if next >= st.Nvram.Length then 0 else next
        st.NvramDirty <- true
    | RegNvramWindow o ->
        writeFixedBytes st.Nvram o sz value
        st.NvramDirty <- true
    | _ -> ()

// ---- High-level Apple NVRAM key=value\0 Store Helpers ----------------------

let private findNvramEnd (nv: byte[]) : int =
    // NVRAM variables are packed as "key=value\0key2=value2\0\0"
    let mutable i = 0
    let mutable done_ = false
    while i < nv.Length && not done_ do
        if nv.[i] = 0uy then
            done_ <- true
        else
            while i < nv.Length && nv.[i] <> 0uy do i <- i + 1
            if i < nv.Length then i <- i + 1
    i

let getNvramVar (st: State) (key: string) : string option =
    let nv = st.Nvram
    let mutable pos = 0
    let mutable found = None
    while pos < nv.Length && nv.[pos] <> 0uy && Option.isNone found do
        let start = pos
        while pos < nv.Length && nv.[pos] <> 0uy do pos <- pos + 1
        let len = pos - start
        if len > key.Length + 1 && nv.[start + key.Length] = byte '=' then
            let mutable eq = true
            let mutable k = 0
            while k < key.Length && eq do
                if nv.[start + k] <> byte key.[k] then eq <- false
                k <- k + 1
            if eq then
                let vStart = start + key.Length + 1
                let vLen = len - (key.Length + 1)
                let chars = Array.zeroCreate<char> vLen
                let mutable j = 0
                while j < vLen do
                    chars.[j] <- char nv.[vStart + j]
                    j <- j + 1
                found <- Some (System.String(chars))
        if pos < nv.Length then pos <- pos + 1
    found

let setNvramVar (st: State) (key: string) (value: string) : bool =
    if key.Length = 0 then false
    else
        let nv = st.Nvram
        // Rebuild NVRAM buffer without any previous entry for `key`, then append `key=value\0`
        let tmp = Array.zeroCreate<byte> nv.Length
        let mutable dst = 0
        let mutable pos = 0
        while pos < nv.Length && nv.[pos] <> 0uy do
            let start = pos
            while pos < nv.Length && nv.[pos] <> 0uy do pos <- pos + 1
            let len = pos - start
            let isMatch =
                if len > key.Length && nv.[start + key.Length] = byte '=' then
                    let mutable eq = true
                    let mutable k = 0
                    while k < key.Length && eq do
                        if nv.[start + k] <> byte key.[k] then eq <- false
                        k <- k + 1
                    eq
                else false
            if not isMatch && dst + len + 1 < tmp.Length then
                let mutable j = 0
                while j < len do
                    tmp.[dst + j] <- nv.[start + j]
                    j <- j + 1
                tmp.[dst + len] <- 0uy
                dst <- dst + len + 1
            if pos < nv.Length then pos <- pos + 1
        let need = key.Length + 1 + value.Length + 2 // key=value\0\0
        if dst + need > tmp.Length then false
        else
            let mutable i = 0
            while i < key.Length do
                tmp.[dst] <- byte key.[i]
                dst <- dst + 1
                i <- i + 1
            tmp.[dst] <- byte '='
            dst <- dst + 1
            i <- 0
            while i < value.Length do
                tmp.[dst] <- byte value.[i]
                dst <- dst + 1
                i <- i + 1
            tmp.[dst] <- 0uy
            i <- 0
            while i < nv.Length do
                nv.[i] <- tmp.[i]
                i <- i + 1
            st.NvramDirty <- true
            true

let readBootArgs (st: State) : string =
    let mutable n = 0
    while n < st.BootArgsBuf.Length && st.BootArgsBuf.[n] <> 0uy do n <- n + 1
    let chars = Array.zeroCreate<char> n
    let mutable i = 0
    while i < n do
        chars.[i] <- char st.BootArgsBuf.[i]
        i <- i + 1
    System.String(chars)
