module VmAppleBdif

// ============================================================================
// Phase 2.4: Pure-F# vmapple-bdif MMIO Paravirt Block Device.
//
// Used by AVPBooter / iBoot early in macOS guest boot (before virtio-blk
// attaches) to access:
//   - Slot 0: aux-storage (Apple auxiliary boot/NVRAM/secure-boot metadata)
//   - Slot 1: root-disk   (macOS APFS container / preboot / kernelcache)
//
// Obeys os/ARCHITECTURE.md strictly:
//   - Zero ambient authority: takes explicit attenuated BlockBacking delegates
//     for aux-storage and root-disk, plus explicit GuestDma and IrqSink.
//   - Fixed 4 KiB streaming scratch window keeps bulk disk I/O off the
//     Cheney managed heap.
//   - Strict overflow-safe bounds checks, read-only enforcement, and clean
//     denial with zero side effects on unattached devices.
// ============================================================================

open VmAppleAdt

[<Literal>]
let BDIF_VERSION = 0x00010000u

[<Literal>]
let BDIF_MAX_TRANSFER = 0x1000000 // 16 MiB bounded single request

// Status bits
[<Literal>]
let STATUS_READY = 0x01u
[<Literal>]
let STATUS_DONE = 0x02u
[<Literal>]
let STATUS_ERR_INVALID_DEV = 0x04u
[<Literal>]
let STATUS_ERR_OOB = 0x08u
[<Literal>]
let STATUS_ERR_RO = 0x10u
[<Literal>]
let STATUS_ERR_DMA = 0x20u
[<Literal>]
let STATUS_ERR_IO = 0x40u
[<Literal>]
let STATUS_ERR_CMD = 0x80u

// Device capability flags
[<Literal>]
let DEV_FLAG_PRESENT = 0x01u
[<Literal>]
let DEV_FLAG_READONLY = 0x02u

// Command codes
[<Literal>]
let CMD_READ = 1u
[<Literal>]
let CMD_WRITE = 2u
[<Literal>]
let CMD_FLUSH = 3u
[<Literal>]
let CMD_INFO = 4u

// MMIO offsets
[<Literal>]
let OFF_VERSION = 0x000
[<Literal>]
let OFF_STATUS = 0x004
[<Literal>]
let OFF_INT_MASK = 0x008
[<Literal>]
let OFF_INT_STATUS = 0x00C
[<Literal>]
let OFF_DEV_SELECT = 0x010     // 0 = aux-storage, 1 = root-disk
[<Literal>]
let OFF_CMD = 0x014
[<Literal>]
let OFF_OFFSET_LO = 0x018
[<Literal>]
let OFF_OFFSET_HI = 0x01C
[<Literal>]
let OFF_LENGTH = 0x020
[<Literal>]
let OFF_DMA_IPA_LO = 0x028
[<Literal>]
let OFF_DMA_IPA_HI = 0x02C
[<Literal>]
let OFF_DEV_SIZE_LO = 0x030
[<Literal>]
let OFF_DEV_SIZE_HI = 0x034
[<Literal>]
let OFF_DEV_BLKSIZE = 0x038
[<Literal>]
let OFF_DEV_FLAGS = 0x03C
[<Literal>]
let OFF_DESC_IPA_LO = 0x040    // Packed 32-byte DMA command descriptor
[<Literal>]
let OFF_DESC_IPA_HI = 0x044

// ---- Attenuated Block Backing & Typed DUs ----------------------------------

/// Explicit attenuated block backing capability (no disk numbers, no global lookup).
type BlockBacking =
    { SectorSize: int
      TotalBytes: uint64
      ReadOnly: bool
      ReadAt: uint64 -> byte[] -> int -> int -> bool
      WriteAt: uint64 -> byte[] -> int -> int -> bool
      Flush: unit -> bool }

type BdifSlot =
    | SlotAuxStorage
    | SlotRootDisk
    | SlotUnknown of uint32

type BdifCommand =
    | BdifRead
    | BdifWrite
    | BdifFlush
    | BdifInfo
    | BdifUnknownCmd of uint32

type BdifInit =
    { Dma: GuestDma
      RaiseIrq: IrqSink
      AuxStorage: BlockBacking option
      RootDisk: BlockBacking option }

type State =
    { Dma: GuestDma
      RaiseIrq: IrqSink
      AuxStorage: BlockBacking option
      RootDisk: BlockBacking option
      mutable Status: uint32
      mutable IntMask: uint32
      mutable IntStatus: uint32
      mutable SelectedDev: uint32
      mutable OffsetLo: uint32
      mutable OffsetHi: uint32
      mutable Length: uint32
      mutable BufIpaLo: uint32
      mutable BufIpaHi: uint32
      mutable DescIpaLo: uint32
      mutable ReadOps: int64
      mutable WriteOps: int64
      mutable FlushOps: int64
      mutable BytesRead: int64
      mutable BytesWritten: int64 }

let create (init: BdifInit) : State =
    { Dma = init.Dma
      RaiseIrq = init.RaiseIrq
      AuxStorage = init.AuxStorage
      RootDisk = init.RootDisk
      Status = STATUS_READY
      IntMask = 0u
      IntStatus = 0u
      SelectedDev = 0u
      OffsetLo = 0u
      OffsetHi = 0u
      Length = 0u
      BufIpaLo = 0u
      BufIpaHi = 0u
      DescIpaLo = 0u
      ReadOps = 0L
      WriteOps = 0L
      FlushOps = 0L
      BytesRead = 0L
      BytesWritten = 0L }

let decodeSlot (raw: uint32) : BdifSlot =
    if raw = 0u then SlotAuxStorage
    elif raw = 1u then SlotRootDisk
    else SlotUnknown raw

let decodeCommand (raw: uint32) : BdifCommand =
    if raw = CMD_READ then BdifRead
    elif raw = CMD_WRITE then BdifWrite
    elif raw = CMD_FLUSH then BdifFlush
    elif raw = CMD_INFO then BdifInfo
    else BdifUnknownCmd raw

let private resolveBacking (st: State) (slot: BdifSlot) : BlockBacking option =
    match slot with
    | SlotAuxStorage -> st.AuxStorage
    | SlotRootDisk -> st.RootDisk
    | SlotUnknown _ -> None

let private complete (st: State) (errFlags: uint32) : unit =
    st.Status <- STATUS_READY ||| STATUS_DONE ||| errFlags
    st.IntStatus <- st.IntStatus ||| 1u
    if (st.IntMask &&& 1u) <> 0u then
        st.RaiseIrq ()

let private rangeInBounds (totalBytes: uint64) (off: uint64) (len: uint64) : bool =
    off <= totalBytes && len <= (totalBytes - off)

let executeCommand (st: State) (slot: BdifSlot) (cmd: BdifCommand) (diskOffset: uint64) (bufIpa: GuestIpa) (len: int) : bool =
    match resolveBacking st slot with
    | None ->
        complete st STATUS_ERR_INVALID_DEV
        false
    | Some backing ->
        match cmd with
        | BdifInfo ->
            complete st 0u
            true
        | BdifFlush ->
            if backing.Flush () then
                st.FlushOps <- st.FlushOps + 1L
                complete st 0u
                true
            else
                complete st STATUS_ERR_IO
                false
        | BdifRead ->
            if len < 0 || len > BDIF_MAX_TRANSFER || not (rangeInBounds backing.TotalBytes diskOffset (uint64 len)) then
                complete st STATUS_ERR_OOB
                false
            else
                let scratch = Array.zeroCreate<byte> 4096
                let mutable done_ = 0
                let mutable err = 0u
                while done_ < len && err = 0u do
                    let chunk = if len - done_ < 4096 then len - done_ else 4096
                    if not (backing.ReadAt (diskOffset + uint64 done_) scratch 0 chunk) then
                        err <- STATUS_ERR_IO
                    elif not (st.Dma.WriteBytes (addGuestIpa bufIpa (uint64 done_)) scratch 0 chunk) then
                        err <- STATUS_ERR_DMA
                    else
                        done_ <- done_ + chunk
                if err = 0u then
                    st.ReadOps <- st.ReadOps + 1L
                    st.BytesRead <- st.BytesRead + int64 len
                    complete st 0u
                    true
                else
                    complete st err
                    false
        | BdifWrite ->
            if backing.ReadOnly then
                complete st STATUS_ERR_RO
                false
            elif len < 0 || len > BDIF_MAX_TRANSFER || not (rangeInBounds backing.TotalBytes diskOffset (uint64 len)) then
                complete st STATUS_ERR_OOB
                false
            else
                let scratch = Array.zeroCreate<byte> 4096
                let mutable done_ = 0
                let mutable err = 0u
                while done_ < len && err = 0u do
                    let chunk = if len - done_ < 4096 then len - done_ else 4096
                    if not (st.Dma.ReadBytes (addGuestIpa bufIpa (uint64 done_)) scratch 0 chunk) then
                        err <- STATUS_ERR_DMA
                    elif not (backing.WriteAt (diskOffset + uint64 done_) scratch 0 chunk) then
                        err <- STATUS_ERR_IO
                    else
                        done_ <- done_ + chunk
                if err = 0u then
                    st.WriteOps <- st.WriteOps + 1L
                    st.BytesWritten <- st.BytesWritten + int64 len
                    complete st 0u
                    true
                else
                    complete st err
                    false
        | BdifUnknownCmd _ ->
            complete st STATUS_ERR_CMD
            false

let private getU32Le (b: byte[]) (o: int) : uint32 =
    uint32 b.[o] ||| (uint32 b.[o + 1] <<< 8) ||| (uint32 b.[o + 2] <<< 16) ||| (uint32 b.[o + 3] <<< 24)

let private getU64Le (b: byte[]) (o: int) : uint64 =
    uint64 (getU32Le b o) ||| (uint64 (getU32Le b (o + 4)) <<< 32)

/// Execute a 32-byte packed BDIF command descriptor from guest RAM:
///   +0x00 devSlot (u32)  +0x04 cmd (u32)  +0x08 length (u32)  +0x0C reserved (u32)
///   +0x10 diskOffset (u64) +0x18 guestBufIpa (u64)
let private executeDescriptor (st: State) (descIpa: GuestIpa) : bool =
    let desc = Array.zeroCreate<byte> 32
    if not (st.Dma.ReadBytes descIpa desc 0 32) then
        complete st STATUS_ERR_DMA
        false
    else
        let slot = decodeSlot (getU32Le desc 0)
        let cmd = decodeCommand (getU32Le desc 4)
        let len = int (getU32Le desc 8)
        let diskOff = getU64Le desc 16
        let bufIpa = mkGuestIpa (getU64Le desc 24)
        executeCommand st slot cmd diskOff bufIpa len

let mmioRead (st: State) (off: int) (size: int) : uint64 =
    let sz = if size < 1 then 1 elif size > 8 then 8 else size
    if off = OFF_VERSION then uint64 BDIF_VERSION
    elif off = OFF_STATUS then uint64 st.Status
    elif off = OFF_INT_MASK then uint64 st.IntMask
    elif off = OFF_INT_STATUS then uint64 st.IntStatus
    elif off = OFF_DEV_SELECT then uint64 st.SelectedDev
    elif off = OFF_OFFSET_LO then
        let full = uint64 st.OffsetLo ||| (uint64 st.OffsetHi <<< 32)
        if sz = 8 then full else uint64 st.OffsetLo
    elif off = OFF_OFFSET_HI then uint64 st.OffsetHi
    elif off = OFF_LENGTH then uint64 st.Length
    elif off = OFF_DMA_IPA_LO then
        let full = uint64 st.BufIpaLo ||| (uint64 st.BufIpaHi <<< 32)
        if sz = 8 then full else uint64 st.BufIpaLo
    elif off = OFF_DMA_IPA_HI then uint64 st.BufIpaHi
    elif off = OFF_DEV_SIZE_LO then
        match resolveBacking st (decodeSlot st.SelectedDev) with
        | Some b -> if sz = 8 then b.TotalBytes else b.TotalBytes &&& 0xFFFFFFFFUL
        | None -> 0UL
    elif off = OFF_DEV_SIZE_HI then
        match resolveBacking st (decodeSlot st.SelectedDev) with
        | Some b -> b.TotalBytes >>> 32
        | None -> 0UL
    elif off = OFF_DEV_BLKSIZE then
        match resolveBacking st (decodeSlot st.SelectedDev) with
        | Some b -> uint64 b.SectorSize
        | None -> 0UL
    elif off = OFF_DEV_FLAGS then
        match resolveBacking st (decodeSlot st.SelectedDev) with
        | Some b -> uint64 (DEV_FLAG_PRESENT ||| (if b.ReadOnly then DEV_FLAG_READONLY else 0u))
        | None -> 0UL
    else 0UL

let mmioWrite (st: State) (off: int) (size: int) (value: uint64) : unit =
    let sz = if size < 1 then 1 elif size > 8 then 8 else size
    let v32 = uint32 (value &&& 0xFFFFFFFFUL)
    if off = OFF_INT_MASK then st.IntMask <- v32
    elif off = OFF_INT_STATUS then st.IntStatus <- st.IntStatus &&& ~~~v32
    elif off = OFF_DEV_SELECT then st.SelectedDev <- v32
    elif off = OFF_OFFSET_LO then
        st.OffsetLo <- v32
        if sz = 8 then st.OffsetHi <- uint32 (value >>> 32)
    elif off = OFF_OFFSET_HI then st.OffsetHi <- v32
    elif off = OFF_LENGTH then st.Length <- v32
    elif off = OFF_DMA_IPA_LO then
        st.BufIpaLo <- v32
        if sz = 8 then st.BufIpaHi <- uint32 (value >>> 32)
    elif off = OFF_DMA_IPA_HI then st.BufIpaHi <- v32
    elif off = OFF_CMD then
        let diskOff = uint64 st.OffsetLo ||| (uint64 st.OffsetHi <<< 32)
        let bufIpa = mkGuestIpa (uint64 st.BufIpaLo ||| (uint64 st.BufIpaHi <<< 32))
        executeCommand st (decodeSlot st.SelectedDev) (decodeCommand v32) diskOff bufIpa (int st.Length) |> ignore
    elif off = OFF_DESC_IPA_LO then
        st.DescIpaLo <- v32
        if sz = 8 then
            executeDescriptor st (mkGuestIpa value) |> ignore
    elif off = OFF_DESC_IPA_HI then
        let descIpa = mkGuestIpa (uint64 st.DescIpaLo ||| (uint64 v32 <<< 32))
        executeDescriptor st descIpa |> ignore
