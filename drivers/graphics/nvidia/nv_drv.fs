module Rbt.Drivers.Nvidia.Driver

// =============================================================================
// Bare-Metal RBT-OS NVIDIA GSP-RM Driver Entry (RPK1-Ready, Pure F#)
// =============================================================================
// Freestanding-compatible (zero BCL deps, zero global mutable device state).
// Wires:
//   PCI Probe -> VRAM & 5-Level MMU Init -> GSP-RM Boot Handshake ->
//   GPFIFO Channel & Compute/DMA Object Alloc -> Pushbuffer Submit & Doorbell ->
//   Semaphore Poll -> Clean Teardown.

open Rbt.Drivers.Nvidia.Regs
open Rbt.Drivers.Nvidia.GspRpc
open Rbt.Drivers.Nvidia.Mmu

[<Struct>]
type NvDriverError =
    | ErrInvalidPciBars
    | ErrUnsupportedDevice
    | ErrArchMismatch
    | ErrNoVram
    | ErrNoPinnedFirmware
    | ErrDmaAllocFailed
    | ErrGspBootTimeout
    | ErrGspRpcFailed of code: int
    | ErrChannelNotReady
    | ErrRingFull
    | ErrNotInitialized

type NvChannel = {
    ChannelId: uint32
    HClient: uint32
    HDevice: uint32
    HSubdevice: uint32
    HChannel: uint32
    HComputeObj: uint32
    HDmaObj: uint32
    InstBlockOff: int
    InstBlockPhys: uint64
    GpFifoOff: int
    GpFifoPhys: uint64
    GpFifoGpuVa: uint64
    GpFifoEntries: int
    UserdOff: int
    UserdPhys: uint64
    SemaphoreOff: int
    SemaphoreGpuVa: uint64
    mutable GpPut: int
    mutable NextFence: uint32
    mutable Active: bool
}

type NvDevice = {
    Bus: NvMmioBus
    Bars: NvPciBars
    PciInfo: NvPciDeviceInfo
    Arch: NvArch
    ChipCode: int
    VramBytes: uint64
    Firmware: PinnedGspFirmware
    Pool: DmaPagePool
    mutable AddrSpace: GpuAddressSpace voption
    mutable TxQueue: GspQueueRing voption
    mutable RxQueue: GspQueueRing voption
    mutable GspBooted: bool
    mutable Channel: NvChannel voption
    mutable DoorbellCount: int
}

let inline private writeU32 (b: byte[]) (off: int) (v: uint32) =
    b.[off]     <- byte (v &&& 0xFFu)
    b.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    b.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    b.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let inline private readU32 (b: byte[]) (off: int) : uint32 =
    uint32 b.[off]
    ||| (uint32 b.[off + 1] <<< 8)
    ||| (uint32 b.[off + 2] <<< 16)
    ||| (uint32 b.[off + 3] <<< 24)

/// Step 1: Probe PCI device, validate BAR0/BAR1, decode PMC_BOOT_42, VRAM size, & pinned GSP FW.
let nvProbe (bus: NvMmioBus) (bars: NvPciBars) (dmaMem: byte[]) (dmaPhysBase: uint64) : Result<NvDevice, NvDriverError> =
    if not (validatePciBars bars) then
        Error ErrInvalidPciBars
    else
        match tryLookupPciDevice bars.VendorId bars.DeviceId with
        | ValueNone -> Error ErrUnsupportedDevice
        | ValueSome pciInfo ->
            let boot0 = mmioRd32 bus Offset.PmcBoot0
            let boot42 = mmioRd32 bus Offset.PmcBoot42
            let arch, chipCode = decodeArchFromBoot42 boot42
            if boot0 = 0xFFFFFFFFu || boot42 = 0xFFFFFFFFu || arch = NvArch.ArchUnknown || arch <> pciInfo.Arch then
                Error ErrArchMismatch
            else
                let vramBytes = decodeVramBytes (mmioRd32 bus Offset.PfbLocalMemRange)
                if vramBytes = 0UL then
                    Error ErrNoVram
                else
                    match tryLookupPinnedFirmware arch with
                    | ValueNone -> Error ErrNoPinnedFirmware
                    | ValueSome fw ->
                        let pool = DmaPagePool.create dmaMem dmaPhysBase
                        Ok { Bus = bus
                             Bars = bars
                             PciInfo = pciInfo
                             Arch = arch
                             ChipCode = chipCode
                             VramBytes = vramBytes
                             Firmware = fw
                             Pool = pool
                             AddrSpace = ValueNone
                             TxQueue = ValueNone
                             RxQueue = ValueNone
                             GspBooted = false
                             Channel = ValueNone
                             DoorbellCount = 0 }

/// Step 2: Initialize GPU MMU page tables (VER2 5-level for TU10x/GA10x/AD10x,
/// VER3 6-level for Blackwell GB20x) and flush HUBMMU TLB.
let nvInitVramAndMmu (dev: NvDevice) : Result<GpuAddressSpace, NvDriverError> =
    let gmmuVer =
        if dev.Arch = NvArch.ArchBlackwell then GmmuVersion.GmmuVer3
        else GmmuVersion.GmmuVer2
    match GpuAddressSpace.createForVersion dev.Pool Aperture.SysCoherent gmmuVer with
    | ValueNone -> Error ErrDmaAllocFailed
    | ValueSome aspc ->
        dev.AddrSpace <- ValueSome aspc
        // Program TLB invalidate PDB and trigger full VA invalidation
        let pdbWord = uint32 ((aspc.RootPde3Phys >>> 12) &&& 0xFFFFFFFFUL)
        mmioWr32 dev.Bus Offset.PfbMmuTlbInvPdb pdbWord
        mmioWr32 dev.Bus Offset.PfbMmuTlbInv Bits.TlbInvTriggerAllVa
        mmioSfence dev.Bus
        Ok aspc

/// Step 3: Allocate GSP-RM TX/RX SPSC RPC rings IN-PLACE in DMA memory, start RISC-V/Falcon GSP boot,
/// send SET_REGISTRY + GSP_SET_SYSTEM_INFO, and wait for GSP_INIT_DONE event.
/// `gspServiceStep` is an optional callback invoked when polling (used by offline
/// virtual GSP responder; on hardware pass `fun () -> ()`).
let nvBootGsp (dev: NvDevice) (gspServiceStep: unit -> unit) : Result<unit, NvDriverError> =
    let ringPages = 16
    let allocPagesNeeded = ringPages + 2
    match DmaPagePool.allocPages dev.Pool allocPagesNeeded, DmaPagePool.allocPages dev.Pool allocPagesNeeded with
    | ValueSome (txOff, txPhys), ValueSome (rxOff, rxPhys) ->
        match GspQueueRing.createAt dev.Pool.Mem txOff txPhys ringPages,
              GspQueueRing.createAt dev.Pool.Mem rxOff rxPhys ringPages with
        | Ok txQ, Ok rxQ ->
            dev.TxQueue <- ValueSome txQ
            dev.RxQueue <- ValueSome rxQ

            // Program GSP Falcon/RISC-V boot control & queue mailboxes
            if dev.Firmware.RequiresRiscvBoot then
                mmioWr32 dev.Bus Offset.PgspRiscvBcrCtrl (Bits.RiscvBcrValid ||| Bits.RiscvBcrCoreRiscv)
                mmioWr32 dev.Bus Offset.PgspRiscvCpuCtl Bits.RiscvCpuCtlStartCpu
            mmioWr32 dev.Bus Offset.PgspFalconMailbox0 (uint32 (txPhys &&& 0xFFFFFFFFUL))
            mmioWr32 dev.Bus Offset.PgspFalconMailbox1 (uint32 (rxPhys &&& 0xFFFFFFFFUL))
            mmioWr32 dev.Bus Offset.PgspQueueHead0 0u
            mmioWr32 dev.Bus Offset.PgspQueueTail0 0u
            mmioSfence dev.Bus

            // Send initial SET_REGISTRY + GSP_SET_SYSTEM_INFO RPCs
            let regPay = RpcBuilders.buildSetRegistry 0x52425401u 1u
            let sysPay = RpcBuilders.buildSetSystemInfo dev.Bars.Bar0Phys dev.Bars.Bar1Phys dev.VramBytes dev.Bars.DeviceId
            match GspQueueRing.enqueue txQ Const.FnSetRegistry Const.NvOk regPay with
            | Error _ -> Error (ErrGspRpcFailed 1)
            | Ok _ ->
                match GspQueueRing.enqueue txQ Const.FnGspSetSystemInfo Const.NvOk sysPay with
                | Error _ -> Error (ErrGspRpcFailed 2)
                | Ok _ ->
                    // Notify GSP via queue head register
                    mmioWr32 dev.Bus Offset.PgspQueueHead0 (uint32 (GspQueueRing.getWritePtr txQ))
                    mmioSfence dev.Bus

                    // Poll RX queue for GSP_INIT_DONE event
                    let mutable doneBoot = false
                    let mutable tries = 0
                    let mutable errOpt : NvDriverError voption = ValueNone
                    while not doneBoot && tries < 64 && errOpt.IsNone do
                        gspServiceStep ()
                        match GspQueueRing.dequeue rxQ with
                        | Ok msg ->
                            if msg.Function = Const.EvGspInitDone && msg.RpcResult = Const.NvOk then
                                doneBoot <- true
                            elif msg.RpcResult <> Const.NvOk then
                                errOpt <- ValueSome (ErrGspRpcFailed 3)
                        | Error ErrQueueEmpty -> ()
                        | Error _ -> errOpt <- ValueSome (ErrGspRpcFailed 4)
                        tries <- tries + 1

                    match errOpt with
                    | ValueSome e -> Error e
                    | ValueNone ->
                        if doneBoot then
                            dev.GspBooted <- true
                            Ok ()
                        else
                            Error ErrGspBootTimeout
        | _ -> Error ErrDmaAllocFailed
    | _ -> Error ErrDmaAllocFailed

let private sendRmRpc (dev: NvDevice) (gspServiceStep: unit -> unit) (fnCode: uint32) (payload: byte[]) : Result<GspRpcMessage, NvDriverError> =
    match dev.TxQueue, dev.RxQueue with
    | ValueSome txQ, ValueSome rxQ when dev.GspBooted ->
        match GspQueueRing.enqueue txQ fnCode Const.NvOk payload with
        | Error _ -> Error (ErrGspRpcFailed 10)
        | Ok _ ->
            mmioWr32 dev.Bus Offset.PgspQueueHead0 (uint32 (GspQueueRing.getWritePtr txQ))
            mmioSfence dev.Bus
            let mutable reply : Result<GspRpcMessage, NvDriverError> = Error ErrGspBootTimeout
            let mutable tries = 0
            let mutable got = false
            while not got && tries < 32 do
                gspServiceStep ()
                match GspQueueRing.dequeue rxQ with
                | Ok msg ->
                    got <- true
                    if msg.RpcResult = Const.NvOk then reply <- Ok msg
                    else reply <- Error (ErrGspRpcFailed 11)
                | Error ErrQueueEmpty -> ()
                | Error _ ->
                    got <- true
                    reply <- Error (ErrGspRpcFailed 12)
                tries <- tries + 1
            reply
    | _ -> Error ErrNotInitialized

/// Issue an RM_CONTROL RPC via GSP-RM (e.g. GPU info / SM count / VRAM query).
let nvRmControl (dev: NvDevice) (gspServiceStep: unit -> unit) (hClient: uint32) (hObject: uint32) (cmd: uint32) (paramsBuf: byte[]) : Result<GspRpcMessage, NvDriverError> =
    sendRmRpc dev gspServiceStep Const.FnGspRmControl (RpcBuilders.buildRmControl hClient hObject cmd 0u paramsBuf)

/// Step 4: Allocate GPFIFO channel, Instance Block (NV_RAMIN), UserD, Semaphore page,
/// map them into 5-level MMU, and allocate Compute + DMA Copy classes via GSP RM_ALLOC.
let nvCreateChannel (dev: NvDevice) (gspServiceStep: unit -> unit) (channelId: uint32) : Result<NvChannel, NvDriverError> =
    match dev.AddrSpace with
    | ValueNone -> Error ErrNotInitialized
    | ValueSome aspc ->
        if not dev.GspBooted then Error ErrNotInitialized
        else
            match DmaPagePool.allocPages dev.Pool 1, // Instance Block (4 KiB)
                  DmaPagePool.allocPages dev.Pool 1, // GPFIFO Ring (512 x 8B = 4 KiB)
                  DmaPagePool.allocPages dev.Pool 1, // UserD (4 KiB)
                  DmaPagePool.allocPages dev.Pool 1 with // Semaphore page (4 KiB)
            | ValueSome (instOff, instPhys),
              ValueSome (gpOff, gpPhys),
              ValueSome (userdOff, userdPhys),
              ValueSome (semOff, semPhys) ->
                let gpVa  = 0x0000_0001_0000_0000UL + uint64 channelId * 0x0010_0000UL
                let semVa = gpVa + 0x10000UL
                let ok1 = GpuAddressSpace.mapPage4K aspc gpVa gpPhys Aperture.SysCoherent false
                let ok2 = GpuAddressSpace.mapPage4K aspc semVa semPhys Aperture.SysCoherent false
                if not (ok1 && ok2) then Error ErrDmaAllocFailed
                else
                    let instCfg : InstanceBlockConfig =
                        { PdbPhysAddr = aspc.RootPde3Phys
                          PdbAperture = Aperture.SysCoherent
                          GpFifoGpuVa = gpVa
                          GpFifoLog2Entries = 9 // 512 entries
                          UserdPhysAddr = userdPhys }
                    if not (InstanceBlock.writeForVersion dev.Pool.Mem instOff aspc.Version instCfg) then Error ErrDmaAllocFailed
                    else
                        let hClient    = 0xC1D00001u
                        let hDevice    = 0xC1D00002u
                        let hSubdev    = 0xC1D00003u
                        let hChan      = 0xC1D00010u + channelId
                        let hCompute   = 0xC1D00020u + channelId
                        let hDma       = 0xC1D00030u + channelId

                        let allocObj parent obj cls =
                            sendRmRpc dev gspServiceStep Const.FnGspRmAlloc (RpcBuilders.buildRmAlloc hClient parent obj cls 0u)
                        let allocChanObj parent obj cls =
                            sendRmRpc dev gspServiceStep Const.FnGspRmAlloc (RpcBuilders.buildRmAllocChannel hClient parent obj cls channelId instPhys)

                        match allocObj hClient hDevice 0x0080u with // NV01_DEVICE_0
                        | Error e -> Error e
                        | Ok _ ->
                            match allocObj hDevice hSubdev 0x2080u with // NV20_SUBDEVICE_0
                            | Error e -> Error e
                            | Ok _ ->
                                match allocChanObj hDevice hChan dev.PciInfo.ChannelClass with
                                | Error e -> Error e
                                | Ok _ ->
                                    match allocObj hChan hCompute dev.PciInfo.ComputeClass with
                                    | Error e -> Error e
                                    | Ok _ ->
                                        match allocObj hChan hDma dev.PciInfo.DmaCopyClass with
                                        | Error e -> Error e
                                        | Ok _ ->
                                            let ch : NvChannel =
                                                { ChannelId = channelId
                                                  HClient = hClient
                                                  HDevice = hDevice
                                                  HSubdevice = hSubdev
                                                  HChannel = hChan
                                                  HComputeObj = hCompute
                                                  HDmaObj = hDma
                                                  InstBlockOff = instOff
                                                  InstBlockPhys = instPhys
                                                  GpFifoOff = gpOff
                                                  GpFifoPhys = gpPhys
                                                  GpFifoGpuVa = gpVa
                                                  GpFifoEntries = 512
                                                  UserdOff = userdOff
                                                  UserdPhys = userdPhys
                                                  SemaphoreOff = semOff
                                                  SemaphoreGpuVa = semVa
                                                  GpPut = 0
                                                  NextFence = 1u
                                                  Active = true }
                                            dev.Channel <- ValueSome ch
                                            Ok ch
            | _ -> Error ErrDmaAllocFailed

/// Step 5: Submit a pushbuffer slice via GPFIFO, update UserD.GP_PUT, and ring doorbell.
let nvSubmitGpfifo (dev: NvDevice) (pushBufGpuVa: uint64) (lengthDwords: uint32) (syncWait: bool) : Result<uint32, NvDriverError> =
    match dev.Channel with
    | ValueNone -> Error ErrChannelNotReady
    | ValueSome ch when not ch.Active -> Error ErrChannelNotReady
    | ValueSome ch ->
        if lengthDwords = 0u || (pushBufGpuVa &&& 3UL) <> 0UL then
            Error ErrRingFull
        else
            let idx = ch.GpPut
            let entryOff = ch.GpFifoOff + idx * 8
            // Exact clc46f.h..clca6f.h GP_ENTRY format:
            //   ENTRY0: GET [31:2] = pushBufGpuVa[31:2]
            //   ENTRY1: GET_HI [7:0], LEVEL [9:9] (0=MAIN), LENGTH [30:10], SYNC [31:31] (1=WAIT)
            let e0 = uint32 (pushBufGpuVa &&& 0xFFFFFFFCUL)
            let hi8 = uint32 ((pushBufGpuVa >>> 32) &&& 0xFFUL)
            let syncBit = if syncWait then (1u <<< 31) else 0u
            let e1 = hi8 ||| ((lengthDwords &&& 0x1FFFFFu) <<< 10) ||| syncBit
            writeU32 dev.Pool.Mem entryOff e0
            writeU32 dev.Pool.Mem (entryOff + 4) e1

            let nextPut = (idx + 1) % ch.GpFifoEntries
            ch.GpPut <- nextPut
            // Update UserD.GP_PUT (offset 0x8C in NV906F_CONTROL)
            writeU32 dev.Pool.Mem (ch.UserdOff + 0x8C) (uint32 nextPut)
            mmioSfence dev.Bus
            // Ring Usermode Doorbell with channel token
            mmioWr32 dev.Bus Offset.UsermodeNotifyChannelPending ch.ChannelId
            dev.DoorbellCount <- dev.DoorbellCount + 1
            let fence = ch.NextFence
            ch.NextFence <- fence + 1u
            Ok fence

/// Read current semaphore value from channel's coherent semaphore page.
let nvReadSemaphore (dev: NvDevice) : uint32 =
    match dev.Channel with
    | ValueSome ch -> readU32 dev.Pool.Mem ch.SemaphoreOff
    | ValueNone -> 0u

/// Step 6: Clean channel & RM object teardown via GSP RM_FREE.
let nvTeardown (dev: NvDevice) (gspServiceStep: unit -> unit) : Result<unit, NvDriverError> =
    match dev.Channel with
    | ValueNone -> Ok ()
    | ValueSome ch ->
        let freeObj parent obj =
            sendRmRpc dev gspServiceStep Const.FnFree (RpcBuilders.buildRmFree ch.HClient parent obj)
        let r1 = freeObj ch.HChannel ch.HDmaObj
        let r2 = freeObj ch.HChannel ch.HComputeObj
        let r3 = freeObj ch.HDevice ch.HChannel
        ch.Active <- false
        dev.Channel <- ValueNone
        match r1, r2, r3 with
        | Ok _, Ok _, Ok _ -> Ok ()
        | Error e, _, _ | _, Error e, _ | _, _, Error e -> Error e
